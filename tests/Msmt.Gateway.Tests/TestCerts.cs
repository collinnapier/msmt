using Msmt.Gateway.Certificates;

namespace Msmt.Gateway.Tests;

/// <summary>Dev certificates for node-a / node-b generated once per test run into a temp directory.</summary>
public sealed class TestCerts
{
    private static readonly Lazy<TestCerts> Shared = new(() => new TestCerts());

    private TestCerts()
    {
        Dir = Path.Combine(Path.GetTempPath(), "msmt-gateway-tests", "certs-" + Guid.NewGuid().ToString("N"));
        DevCertificateGenerator.Generate(Dir, ["node-a", "node-b"], force: false);
    }

    public static TestCerts Instance => Shared.Value;

    public string Dir { get; }

    public string PathOf(string file) => Path.Combine(Dir, file);
}
