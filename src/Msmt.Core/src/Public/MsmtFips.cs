using Msmt.Core.Internal.Native;

namespace Msmt.Core;

/// <summary>Whether this process's MSMT TLS runs under the OpenSSL FIPS provider.</summary>
public static class MsmtFips
{
    /// <summary>
    /// Gets whether the OpenSSL FIPS provider is loaded and every algorithm fetch defaults to
    /// <c>fips=yes</c> (configured through <c>OPENSSL_CONF</c>, as in the container image).
    /// </summary>
    /// <exception cref="PlatformNotSupportedException">libmsmttls is not available.</exception>
    public static bool IsEnabled
    {
        get
        {
            MsmtTlsNative.EnsureAvailable();
            return MsmtTlsNative.FipsStatus() == 1;
        }
    }

    /// <summary>Gets the version of the OpenSSL library MSMT TLS runs on.</summary>
    /// <exception cref="PlatformNotSupportedException">libmsmttls is not available.</exception>
    public static string OpenSslVersion
    {
        get
        {
            MsmtTlsNative.EnsureAvailable();
            return MsmtTlsNative.OpenSslVersion();
        }
    }
}
