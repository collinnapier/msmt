using Msmt.Core.Internal.Native;

namespace Msmt.Core.Internal;

/// <summary>
/// One TLS 1.3 connection in libmsmttls. Never touches a socket: received bytes go in through
/// <see cref="Feed"/> and bytes to send come out of <see cref="TakeOutput"/>, which must be called after
/// every other call. Not thread-safe; <see cref="MsmtTlsChannel"/> serialises access.
/// </summary>
internal sealed unsafe class MsmtTlsConnection : IDisposable
{
    private const int ChunkSize = 16 * 1024;

    // Holding the context keeps its native SSL_CTX alive for as long as this connection uses it.
    private readonly MsmtTlsContext context;
    private readonly MsmtTlsNative.ConnectionHandle handle;

    public MsmtTlsConnection(MsmtTlsContext context, string? serverName)
    {
        this.context = context;
        handle = MsmtTlsNative.ConnectionNew(context.Handle, string.IsNullOrEmpty(serverName) ? null : serverName);
        if (handle.IsInvalid)
        {
            throw new InvalidOperationException($"OpenSSL could not create a TLS connection for server name '{serverName}'.");
        }
    }

    /// <summary>Gets whether the connection has ended: close_notify sent or received, or a fatal error.</summary>
    public bool IsClosed { get; private set; }

    public string CipherSuite => MsmtTlsNative.CipherName(handle);

    public int KeyUpdatesReceived => MsmtTlsNative.KeyUpdatesReceived(handle);

    public void Feed(ReadOnlySpan<byte> data)
    {
        fixed (byte* pointer = data)
        {
            Check(MsmtTlsNative.Feed(handle, pointer, (nuint)data.Length));
        }
    }

    /// <summary>Advances the handshake.</summary>
    /// <returns><see langword="true"/> once it has completed.</returns>
    public bool Handshake() => Check(MsmtTlsNative.Handshake(handle)) == MsmtTlsNative.Ok;

    public List<byte[]> TakeOutput()
    {
        List<byte[]> output = [];
        nuint pending;
        while ((pending = MsmtTlsNative.OutputPending(handle)) > 0)
        {
            byte[] chunk = new byte[(int)pending];
            fixed (byte* pointer = chunk)
            {
                nuint taken = MsmtTlsNative.TakeOutput(handle, pointer, pending);
                output.Add(taken == pending ? chunk : chunk[..(int)taken]);
            }
        }

        return output;
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        fixed (byte* pointer = data)
        {
            Check(MsmtTlsNative.Write(handle, pointer, (nuint)data.Length));
        }
    }

    /// <summary>Decrypts all application data that has fully arrived.</summary>
    public List<byte[]> ReadAvailable()
    {
        List<byte[]> received = [];
        byte[] buffer = new byte[ChunkSize];
        while (!IsClosed)
        {
            int status;
            nuint read;
            fixed (byte* pointer = buffer)
            {
                status = Check(MsmtTlsNative.Read(handle, pointer, (nuint)buffer.Length, out read));
            }

            if (status != MsmtTlsNative.Ok)
            {
                break;
            }

            received.Add(buffer[..(int)read]);
        }

        return received;
    }

    /// <summary>Sends a TLS 1.3 KeyUpdate that also asks the peer to update its sending keys.</summary>
    public void KeyUpdate() => Check(MsmtTlsNative.KeyUpdate(handle));

    /// <summary>Queues a close_notify.</summary>
    public void Shutdown()
    {
        Check(MsmtTlsNative.Shutdown(handle));
        IsClosed = true;
    }

    public X509Certificate2? PeerCertificate()
    {
        byte[] buffer = new byte[64 * 1024];
        int length;
        fixed (byte* pointer = buffer)
        {
            length = MsmtTlsNative.PeerCertificateDer(handle, pointer, (nuint)buffer.Length);
        }

        return length > 0 ? X509CertificateLoader.LoadCertificate(buffer.AsSpan(0, length)) : null;
    }

    public void Dispose()
    {
        handle.Dispose();
        GC.KeepAlive(context);
    }

    private int Check(int status)
    {
        if (status == MsmtTlsNative.Closed)
        {
            IsClosed = true;
        }
        else if (status == MsmtTlsNative.Error)
        {
            IsClosed = true;
            throw new IOException($"TLS failed: {MsmtTlsNative.ErrorText(handle)}");
        }

        return status;
    }
}
