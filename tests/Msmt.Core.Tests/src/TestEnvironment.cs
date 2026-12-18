namespace Msmt.Core.Tests;

/// <summary>
/// A test of Windows certificate-store behaviour: on Linux, .NET does not use the CurrentUser
/// CertificateAuthority store when building a chain, so <see cref="MsmtCredentials.FromStore"/> cannot
/// derive trusted authorities from it there.
/// </summary>
public sealed class WindowsOnlyFactAttribute : FactAttribute
{
    public WindowsOnlyFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Depends on Windows certificate-store chain building.";
        }
    }
}
