namespace Msmt.Core.Internal;

/// <summary>A TLS 1.3 connection over a socket that reads and writes concurrently and never blocks a thread.</summary>
internal interface IMsmtTlsChannel : IDisposable
{
    /// <summary>Gets the underlying socket, exposed for socket options and diagnostics.</summary>
    Socket Socket { get; }

    /// <summary>Gets a value indicating whether this channel has been closed or aborted.</summary>
    bool IsClosed { get; }

    /// <summary>Gets a task that completes once this channel has closed and both of its loops have finished.</summary>
    Task Completion { get; }

    /// <summary>Performs the TLS handshake as the connecting side, then starts this channel's loops.</summary>
    /// <param name="credentials">This side's identity and the certificate authorities it trusts.</param>
    /// <param name="serverName">Sent as SNI; the server's certificate must match it.</param>
    /// <param name="cancellation">Abandons the handshake, aborting this channel.</param>
    /// <returns>The server's verified identity.</returns>
    Task<MsmtIdentity> ConnectAsClient(MsmtCredentials credentials, string serverName, CancellationToken cancellation);

    /// <summary>Performs the TLS handshake as the accepting side, then starts this channel's loops.</summary>
    /// <param name="credentials">This side's identity and the certificate authorities it trusts.</param>
    /// <param name="requireFullyQualifiedHostname">Whether the client's server_name must be a DNS host name; otherwise an IP literal is also accepted.</param>
    /// <param name="cancellation">Abandons the handshake, aborting this channel.</param>
    /// <returns>The client's verified identity.</returns>
    Task<MsmtIdentity> AcceptAsServer(MsmtCredentials credentials, bool requireFullyQualifiedHostname, CancellationToken cancellation);

    /// <summary>Reads decrypted application data, waiting until some is available.</summary>
    /// <param name="buffer">Receives the data.</param>
    /// <param name="cancellation">Cancels the wait.</param>
    /// <returns>The number of bytes read, or <c>0</c> once the remote side has closed the connection.</returns>
    /// <exception cref="IOException">The connection failed.</exception>
    ValueTask<int> Read(Memory<byte> buffer, CancellationToken cancellation);

    /// <summary>Encrypts and queues application data for sending, waiting whenever the socket is too far behind to accept more.</summary>
    /// <param name="data">The data to send. Not retained after this call returns.</param>
    /// <param name="cancellation">Cancels waiting to queue; data already queued is still sent.</param>
    /// <returns>A task that completes once all of <paramref name="data"/> has been queued.</returns>
    /// <exception cref="IOException">The connection is closed or failed.</exception>
    Task Write(ReadOnlyMemory<byte> data, CancellationToken cancellation);

    /// <summary>Sends a TLS 1.3 key update, also requesting the peer update its own sending keys.</summary>
    void Rekey();

    /// <summary>Closes the connection gracefully: sends a TLS close notification, lets everything queued go out, then closes the socket.</summary>
    /// <returns>A task that completes once the connection has closed.</returns>
    Task Close();

    /// <summary>Closes the connection immediately, discarding anything not yet sent.</summary>
    /// <param name="reason">Why it is being aborted, thrown by pending and later reads and writes, or <see langword="null"/> for a plain close.</param>
    void Abort(Exception? reason = null);
}

/// <summary>
/// <see cref="IMsmtTlsChannel"/> over the OpenSSL engine (<see cref="MsmtTlsConnection"/>), which never touches
/// the socket: a read loop feeds received bytes in and collects decrypted data, and a single write loop sends
/// whatever the engine produces, in order, so nothing ever needs a socket close to be interrupted.
/// </summary>
/// <param name="socket">The connected socket to run TLS over. Owned by this channel.</param>
/// <param name="stallTimeout">How long sending one chunk may make no progress before the channel is aborted with a <see cref="TimeoutException"/>, or <see langword="null"/> for no limit.</param>
internal sealed class MsmtTlsChannel(Socket socket, TimeSpan? stallTimeout) : IMsmtTlsChannel
{
    private readonly Lock protocolLock = new();
    // Bounded so a peer sending faster than the application reads can't make this side buffer without limit:
    // once it fills, the read loop stops reading the socket and TCP flow control pushes back on the sender.
    private readonly Channel<byte[]> inbound = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly Channel<OutputChunk> outbound = Channel.CreateUnbounded<OutputChunk>(new UnboundedChannelOptions { SingleReader = true });
    private readonly SemaphoreSlim credits = new(16);
    private readonly CancellationTokenSource abortSource = new();
    private readonly TaskCompletionSource completionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);
    private const int ChunkSize = MsmtTlsConnection.ChunkSize;

    // Used by the handshake and then by the read loop, never at the same time.
    private readonly byte[] receiveBuffer = new byte[ChunkSize + 512];
    private MsmtTlsConnection? tls;
    private Task? readLoop;
    private Task? writeLoop;
    private byte[] leftover = [];
    private int leftoverOffset;
    private Exception? fault;
    private int isClosing;
    private int isAborted;

    /// <inheritdoc />
    public Socket Socket => socket;

    /// <inheritdoc />
    public bool IsClosed => Volatile.Read(ref isAborted) != 0;

    /// <inheritdoc />
    public Task Completion => completionSource.Task;

    /// <summary>Gets the negotiated TLS 1.3 cipher suite, once the handshake has completed.</summary>
    internal string? NegotiatedCipherSuite => tls?.CipherSuite;

    /// <summary>Gets how many TLS 1.3 KeyUpdate messages the peer has sent.</summary>
    internal int KeyUpdatesReceived => tls?.KeyUpdatesReceived ?? 0;

    /// <inheritdoc />
    public async Task<MsmtIdentity> ConnectAsClient(MsmtCredentials credentials, string serverName, CancellationToken cancellation)
    {
        Open(credentials, isServer: false, requireFqdn: false, serverName);
        return await Handshake(cancellation);
    }

    /// <inheritdoc />
    public async Task<MsmtIdentity> AcceptAsServer(MsmtCredentials credentials, bool requireFullyQualifiedHostname, CancellationToken cancellation)
    {
        Open(credentials, isServer: true, requireFullyQualifiedHostname, serverName: null);
        return await Handshake(cancellation);
    }

    /// <inheritdoc />
    public async ValueTask<int> Read(Memory<byte> buffer, CancellationToken cancellation)
    {
        if (buffer.Length == 0)
        {
            return 0;
        }

        while (leftoverOffset >= leftover.Length)
        {
            try
            {
                if (!await inbound.Reader.WaitToReadAsync(cancellation))
                {
                    // A waiting reader is told the channel completed without being given the reason it failed.
                    if (fault is not null)
                    {
                        ExceptionDispatchInfo.Capture(fault).Throw();
                    }

                    return 0;
                }
            }
            catch (ChannelClosedException exception) when (exception.InnerException is not null)
            {
                throw exception.InnerException;
            }

            if (inbound.Reader.TryRead(out byte[]? chunk))
            {
                leftover = chunk;
                leftoverOffset = 0;
            }
        }

        int count = Math.Min(buffer.Length, leftover.Length - leftoverOffset);
        leftover.AsMemory(leftoverOffset, count).CopyTo(buffer);
        leftoverOffset += count;
        return count;
    }

    /// <inheritdoc />
    public async Task Write(ReadOnlyMemory<byte> data, CancellationToken cancellation)
    {
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, abortSource.Token);
        ReadOnlyMemory<byte> remaining = data;

        while (remaining.Length > 0)
        {
            ReadOnlyMemory<byte> slice = remaining[..Math.Min(remaining.Length, ChunkSize)];
            remaining = remaining[slice.Length..];

            try
            {
                await credits.WaitAsync(linked.Token);
            }
            catch (OperationCanceledException) when (IsClosed)
            {
                throw ClosedException();
            }

            bool queued = false;
            try
            {
                lock (protocolLock)
                {
                    ThrowIfClosed();
                    tls!.Write(slice.Span);
                    queued = Enqueue(tls.TakeOutput(), releasesCredit: true);
                }
            }
            finally
            {
                if (!queued)
                {
                    credits.Release();
                }
            }
        }
    }

    /// <inheritdoc />
    public void Rekey()
    {
        lock (protocolLock)
        {
            ThrowIfClosed();
            tls!.KeyUpdate();
            Enqueue(tls.TakeOutput(), releasesCredit: false);
        }
    }

    /// <inheritdoc />
    public async Task Close()
    {
        if (Interlocked.Exchange(ref isClosing, 1) != 0)
        {
            await Completion;
            return;
        }

        try
        {
            lock (protocolLock)
            {
                if (tls is { IsClosed: false })
                {
                    tls.Shutdown();
                    Enqueue(tls.TakeOutput(), releasesCredit: false);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or ObjectDisposedException)
        {
        }

        outbound.Writer.TryComplete();

        if (writeLoop is not null)
        {
            await Task.WhenAny(writeLoop, Task.Delay(CloseTimeout));
        }

        Abort();
    }

    /// <inheritdoc />
    public void Abort(Exception? reason = null)
    {
        if (Interlocked.Exchange(ref isAborted, 1) != 0)
        {
            return;
        }

        fault = reason;
        abortSource.Cancel();

        try
        {
            socket.Close();
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
        {
        }

        inbound.Writer.TryComplete(reason);
        outbound.Writer.TryComplete();

        lock (protocolLock)
        {
            tls?.Dispose();
        }

        if (readLoop is null)
        {
            completionSource.TrySetResult();
        }
    }

    /// <inheritdoc />
    public void Dispose() => Abort();

    private void Open(MsmtCredentials credentials, bool isServer, bool requireFqdn, string? serverName)
    {
        try
        {
            if (!isServer && string.IsNullOrWhiteSpace(serverName))
            {
                throw new ArgumentException("A server name is required: it is sent as SNI and the server's certificate is checked against it.", nameof(serverName));
            }

            tls = new MsmtTlsConnection(MsmtTlsContext.For(credentials, isServer, requireFqdn), serverName);
        }
        catch (Exception exception)
        {
            Abort(exception);
            throw;
        }
    }

    private MsmtIdentity PeerIdentity()
    {
        using X509Certificate2 certificate = tls!.PeerCertificate() ?? throw new IOException("The peer presented no certificate.");
        return MsmtIdentity.FromCertificate(certificate);
    }

    private async Task<MsmtIdentity> Handshake(CancellationToken cancellation)
    {

        try
        {
            while (true)
            {
                IReadOnlyList<byte[]> output;
                bool finished = false;
                IOException? failure = null;
                lock (protocolLock)
                {
                    try
                    {
                        finished = tls!.Handshake();
                    }
                    catch (IOException exception)
                    {
                        failure = exception;
                    }

                    // On failure this is the alert telling the peer why.
                    output = tls!.TakeOutput();
                }

                foreach (byte[] chunk in output)
                {
                    try
                    {
                        await socket.SendAsync(chunk, SocketFlags.None, cancellation);
                    }
                    catch (Exception) when (failure is not null)
                    {
                        break;
                    }
                }

                if (failure is not null)
                {
                    ExceptionDispatchInfo.Throw(failure);
                }

                if (finished)
                {
                    break;
                }

                int read = await socket.ReceiveAsync(receiveBuffer, SocketFlags.None, cancellation);
                if (read == 0)
                {
                    throw new IOException("The remote peer closed the connection during the TLS handshake.");
                }

                lock (protocolLock)
                {
                    tls!.Feed(receiveBuffer.AsSpan(0, read));
                }
            }
        }
        catch (Exception exception)
        {
            Abort(exception);
            throw;
        }

        // Read the peer's identity before the loops start: after that the engine is only touched under the
        // lock by the loops themselves.
        MsmtIdentity peer;
        List<byte[]> early;
        try
        {
            lock (protocolLock)
            {
                peer = PeerIdentity();
                early = tls!.ReadAvailable();
                Enqueue(tls.TakeOutput(), releasesCredit: false);
            }
        }
        catch (Exception exception)
        {
            Abort(exception);
            throw;
        }

        foreach (byte[] data in early)
        {
            await inbound.Writer.WriteAsync(data, CancellationToken.None);
        }

        readLoop = Task.Run(ReadLoop);
        writeLoop = Task.Run(WriteLoop);
        _ = Task.WhenAll(readLoop, writeLoop).ContinueWith(_ => completionSource.TrySetResult(), TaskScheduler.Default);
        return peer;
    }

    private async Task ReadLoop()
    {

        try
        {
            while (true)
            {
                int read = await socket.ReceiveAsync(receiveBuffer, SocketFlags.None, abortSource.Token);
                if (read == 0)
                {
                    inbound.Writer.TryComplete();
                    return;
                }

                List<byte[]> received;
                bool isClosed;
                try
                {
                    lock (protocolLock)
                    {
                        tls!.Feed(receiveBuffer.AsSpan(0, read));
                        received = tls.ReadAvailable();
                        // Reading can produce output too: a KeyUpdate reply, or an alert.
                        Enqueue(tls.TakeOutput(), releasesCredit: false);
                        isClosed = tls.IsClosed;
                    }
                }
                catch (IOException)
                {
                    // OpenSSL queues its fatal alert before failing; flush it best-effort.
                    lock (protocolLock)
                    {
                        Enqueue(tls!.TakeOutput(), releasesCredit: false);
                    }

                    throw;
                }

                foreach (byte[] data in received)
                {
                    await inbound.Writer.WriteAsync(data, abortSource.Token);
                }

                if (isClosed)
                {
                    inbound.Writer.TryComplete();
                    return;
                }
            }
        }
        catch (Exception exception) when (!IsClosed || exception is not (OperationCanceledException or ObjectDisposedException or SocketException))
        {
            Abort(exception);
        }
        catch (Exception)
        {
            inbound.Writer.TryComplete();
        }
    }

    private async Task WriteLoop()
    {
        try
        {
            await foreach (OutputChunk chunk in outbound.Reader.ReadAllAsync())
            {
                try
                {
                    using CancellationTokenSource send = CancellationTokenSource.CreateLinkedTokenSource(abortSource.Token);
                    if (stallTimeout is { } limit)
                    {
                        send.CancelAfter(limit);
                    }

                    await socket.SendAsync(chunk.Data, SocketFlags.None, send.Token);
                }
                catch (OperationCanceledException) when (!abortSource.IsCancellationRequested)
                {
                    Abort(new TimeoutException("The remote peer stopped accepting data within the configured stall timeout."));
                    return;
                }
                finally
                {
                    if (chunk.ReleasesCredit)
                    {
                        credits.Release();
                    }
                }
            }

            try
            {
                socket.Shutdown(SocketShutdown.Send);
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
            {
            }
        }
        catch (Exception exception) when (!IsClosed)
        {
            Abort(exception);
        }
        catch (Exception)
        {
        }
    }

    private bool Enqueue(IReadOnlyList<byte[]> output, bool releasesCredit)
    {
        for (int index = 0; index < output.Count; index++)
        {
            outbound.Writer.TryWrite(new OutputChunk(output[index], releasesCredit && index == output.Count - 1));
        }

        return releasesCredit && output.Count > 0;
    }

    private void ThrowIfClosed()
    {
        if (IsClosed || tls!.IsClosed)
        {
            throw ClosedException();
        }
    }

    private IOException ClosedException() =>
        new(fault is null ? "The TLS connection is closed." : $"The TLS connection is closed: {fault.Message}", fault);

    private readonly record struct OutputChunk(byte[] Data, bool ReleasesCredit);
}
