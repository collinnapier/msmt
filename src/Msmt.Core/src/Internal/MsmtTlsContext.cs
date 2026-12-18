using Msmt.Core.Internal.Native;

namespace Msmt.Core.Internal;

/// <summary>
/// The native TLS configuration for one set of credentials in one role, created once and shared by every
/// connection that uses those credentials (Message mode handshakes for every message, so this matters).
/// </summary>
internal sealed class MsmtTlsContext
{
    private static readonly ConditionalWeakTable<MsmtCredentials, ConcurrentDictionary<(bool IsServer, bool RequireFqdn), MsmtTlsContext>> Cache = new();

    private MsmtTlsContext(MsmtTlsNative.ContextHandle handle) => Handle = handle;

    public MsmtTlsNative.ContextHandle Handle { get; }

    /// <summary>Gets the shared context for <paramref name="credentials"/> in the given role.</summary>
    /// <exception cref="NotSupportedException">The identity certificate does not carry an RSA private key.</exception>
    /// <exception cref="InvalidOperationException">OpenSSL rejected the credentials.</exception>
    /// <exception cref="PlatformNotSupportedException">libmsmttls is not available.</exception>
    public static MsmtTlsContext For(MsmtCredentials credentials, bool isServer, bool requireFqdn) =>
        Cache.GetValue(credentials, _ => new()).GetOrAdd((isServer, requireFqdn), key => Create(credentials, key.IsServer, key.RequireFqdn));

    private static unsafe MsmtTlsContext Create(MsmtCredentials credentials, bool isServer, bool requireFqdn)
    {
        MsmtTlsNative.EnsureAvailable();

        using RSA privateKey = credentials.Identity.GetRSAPrivateKey()
            ?? throw new NotSupportedException("Only RSA MSMT identity certificates are supported.");

        string trustedPem = string.Concat(credentials.TrustedAuthorities.Select(authority => authority.ExportCertificatePem() + "\n"));
        string crlPem = string.Concat(credentials.CertificateRevocationLists.Select(ToPem));

        byte* error = stackalloc byte[1024];
        MsmtTlsNative.ContextHandle handle = MsmtTlsNative.ContextNew(
            isServer ? 1 : 0,
            credentials.Identity.ExportCertificatePem(),
            privateKey.ExportPkcs8PrivateKeyPem(),
            trustedPem,
            crlPem.Length == 0 ? null : crlPem,
            requireFqdn ? 1 : 0,
            error,
            1024);

        if (handle.IsInvalid)
        {
            throw new InvalidOperationException($"OpenSSL rejected the MSMT credentials: {Marshal.PtrToStringUTF8((nint)error)}");
        }

        return new MsmtTlsContext(handle);
    }

    private static string ToPem(byte[] crl) =>
        crl.AsSpan().StartsWith("-----BEGIN"u8)
            ? Encoding.ASCII.GetString(crl) + "\n"
            : PemEncoding.WriteString("X509 CRL", crl) + "\n";
}
