namespace Msmt.Core.Tests;

/// <summary>
/// Which OpenSSL mode this test run is in. The container's test stage runs the suite twice and says which
/// pass this is through <c>MSMT_TEST_EXPECT_FIPS</c> (<c>1</c> = FIPS provider only, <c>0</c> = default provider).
/// </summary>
internal static class TestFips
{
    public static bool? Expected => Environment.GetEnvironmentVariable("MSMT_TEST_EXPECT_FIPS") switch
    {
        "1" => true,
        "0" => false,
        _ => null,
    };
}

/// <summary>A test that only means something with the FIPS provider active.</summary>
public sealed class FipsOnlyFactAttribute : FactAttribute
{
    public FipsOnlyFactAttribute()
    {
        if (TestFips.Expected != true)
        {
            Skip = "Runs only in the FIPS test pass (MSMT_TEST_EXPECT_FIPS=1).";
        }
    }
}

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

/// <summary>A test that needs something FIPS forbids, or checks non-FIPS behaviour.</summary>
public sealed class NonFipsOnlyFactAttribute : FactAttribute
{
    public NonFipsOnlyFactAttribute()
    {
        if (TestFips.Expected != false)
        {
            Skip = "Runs only in the non-FIPS test pass (MSMT_TEST_EXPECT_FIPS=0).";
        }
    }
}
