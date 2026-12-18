using System.Runtime.InteropServices.Marshalling;
using Microsoft.Win32.SafeHandles;

namespace Msmt.Core.Internal.Native;

/// <summary>P/Invoke surface of <c>libmsmttls</c> (native/msmttls/msmttls.h).</summary>
internal static unsafe partial class MsmtTlsNative
{
    public const int Ok = 0;
    public const int WantRead = 1;
    public const int Closed = 2;
    public const int Error = -1;

    private const string Library = "msmttls";

    private static readonly Lazy<bool> IsLoadable = new(() =>
        NativeLibrary.TryLoad(Library, typeof(MsmtTlsNative).Assembly, null, out _));

    /// <summary>Throws a clear error where libmsmttls (and therefore OpenSSL 3) is not available, e.g. on Windows.</summary>
    /// <exception cref="PlatformNotSupportedException">The native library cannot be loaded.</exception>
    public static void EnsureAvailable()
    {
        if (!IsLoadable.Value)
        {
            throw new PlatformNotSupportedException(
                "MSMT TLS requires libmsmttls and OpenSSL 3, which are provided by the Linux container image (see the Dockerfile).");
        }
    }

    [LibraryImport(Library, EntryPoint = "msmt_fips_status")]
    public static partial int FipsStatus();

    [LibraryImport(Library, EntryPoint = "msmt_openssl_version")]
    private static partial nint OpenSslVersionCore();

    public static string OpenSslVersion() => Marshal.PtrToStringUTF8(OpenSslVersionCore()) ?? "";

    [LibraryImport(Library, EntryPoint = "msmt_ctx_new", StringMarshalling = StringMarshalling.Utf8)]
    public static partial ContextHandle ContextNew(int isServer, string certificatePem, string keyPem, string caPem, string? crlPem, int requireFqdn, byte* error, nuint errorLength);

    [LibraryImport(Library, EntryPoint = "msmt_ctx_free")]
    private static partial void ContextFree(nint context);

    [LibraryImport(Library, EntryPoint = "msmt_conn_new", StringMarshalling = StringMarshalling.Utf8)]
    public static partial ConnectionHandle ConnectionNew(ContextHandle context, string? serverName);

    [LibraryImport(Library, EntryPoint = "msmt_conn_free")]
    private static partial void ConnectionFree(nint connection);

    [LibraryImport(Library, EntryPoint = "msmt_conn_feed")]
    public static partial int Feed(ConnectionHandle connection, byte* input, nuint length);

    [LibraryImport(Library, EntryPoint = "msmt_conn_handshake")]
    public static partial int Handshake(ConnectionHandle connection);

    [LibraryImport(Library, EntryPoint = "msmt_conn_output_pending")]
    public static partial nuint OutputPending(ConnectionHandle connection);

    [LibraryImport(Library, EntryPoint = "msmt_conn_take_output")]
    public static partial nuint TakeOutput(ConnectionHandle connection, byte* output, nuint length);

    [LibraryImport(Library, EntryPoint = "msmt_conn_write")]
    public static partial int Write(ConnectionHandle connection, byte* data, nuint length);

    [LibraryImport(Library, EntryPoint = "msmt_conn_read")]
    public static partial int Read(ConnectionHandle connection, byte* buffer, nuint length, out nuint read);

    [LibraryImport(Library, EntryPoint = "msmt_conn_key_update")]
    public static partial int KeyUpdate(ConnectionHandle connection);

    [LibraryImport(Library, EntryPoint = "msmt_conn_shutdown")]
    public static partial int Shutdown(ConnectionHandle connection);

    [LibraryImport(Library, EntryPoint = "msmt_conn_peer_cert_der")]
    public static partial int PeerCertificateDer(ConnectionHandle connection, byte* buffer, nuint length);

    [LibraryImport(Library, EntryPoint = "msmt_conn_cipher_name")]
    private static partial nint CipherNameCore(ConnectionHandle connection);

    public static string CipherName(ConnectionHandle connection) => Marshal.PtrToStringUTF8(CipherNameCore(connection)) ?? "";

    [LibraryImport(Library, EntryPoint = "msmt_conn_key_updates_received")]
    public static partial int KeyUpdatesReceived(ConnectionHandle connection);

    [LibraryImport(Library, EntryPoint = "msmt_conn_error")]
    private static partial nuint ErrorCore(ConnectionHandle connection, byte* buffer, nuint length);

    public static string ErrorText(ConnectionHandle connection)
    {
        Span<byte> buffer = stackalloc byte[1024];
        fixed (byte* pointer = buffer)
        {
            return Encoding.UTF8.GetString(buffer[..(int)ErrorCore(connection, pointer, (nuint)buffer.Length)]);
        }
    }

    internal sealed class ContextHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle()
        {
            ContextFree(handle);
            return true;
        }
    }

    internal sealed class ConnectionHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle()
        {
            ConnectionFree(handle);
            return true;
        }
    }
}
