namespace Msmt.Gateway.Tests;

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

/// <summary>A test that checks behaviour without the FIPS provider.</summary>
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
