using Msmt.Core.Internal.Native;

namespace Msmt.Core.Internal;

/// <summary>
/// One TLS 1.3 connection in libmsmttls. Never touches a socket: received bytes go in through
/// <see cref="Feed"/> and bytes to send come out of <see cref="TakeOutput"/>, which must be called after
/// every other call. Not thread-safe; <see cref="MsmtTlsChannel"/> serialises access.
/// </summary>
internal sealed unsafe class MsmtTlsConnection : IDisposable
{
    public const int ChunkSize = 16 * 1024;

    private readonly MsmtTlsNative.ConnectionHandle handle;
    private readonly byte[] readBuffer = new byte[ChunkSize];

    public MsmtTlsConnection(MsmtTlsContext context, string? serverName)
    {
        // The native connection's server-name callback uses the context's native struct, so the context must
        // stay reachable for as long as this connection is.
        Context = context;
        handle = MsmtTlsNative.ConnectionNew(context.Handle, serverName);
        if (handle.IsInvalid)
        {
            throw new InvalidOperationException("OpenSSL could not create a TLS connection.");
        }
    }

    public MsmtTlsContext Context { get; }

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

    public IReadOnlyList<byte[]> TakeOutput()
    {
        nuint pending = MsmtTlsNative.OutputPending(handle);
        if (pending == 0)
        {
            return [];
        }

        // The output BIO holds everything written so far, so one read drains it.
        byte[] output = new byte[(int)pending];
        fixed (byte* pointer = output)
        {
            nuint taken = MsmtTlsNative.TakeOutput(handle, pointer, pending);
            return [taken == pending ? output : output[..(int)taken]];
        }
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
        while (!IsClosed)
        {
            int status;
            nuint read;
            fixed (byte* pointer = readBuffer)
            {
                status = Check(MsmtTlsNative.Read(handle, pointer, (nuint)readBuffer.Length, out read));
            }

            if (status != MsmtTlsNative.Ok)
            {
                break;
            }

            received.Add(readBuffer[..(int)read]);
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
        int length = MsmtTlsNative.PeerCertificateDer(handle, null, 0);
        if (length <= 0)
        {
            return null;
        }

        byte[] der = new byte[length];
        fixed (byte* pointer = der)
        {
            length = MsmtTlsNative.PeerCertificateDer(handle, pointer, (nuint)der.Length);
        }

        return length > 0 ? X509CertificateLoader.LoadCertificate(der) : null;
    }

    public void Dispose() => handle.Dispose();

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
