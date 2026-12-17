using Msmt.Gateway.Configuration;

namespace Msmt.Gateway.Tests;

public class GatewayOptionsTests
{
    private static GatewayOptions Valid() => new()
    {
        NodeName = "node-a",
        ListenPort = 5001,
        Certificate = new CertificateOptions { CertPem = "a.pem", KeyPem = "a.key", CaPem = "ca.pem" },
        Database = "Data Source=a.db",
        Peers = { ["node-b"] = new PeerOptions { Host = "127.0.0.1", Port = 5002, ServerName = "localhost", ExpectedSubject = "CN=node-b" } },
    };

    [Fact]
    public void Validate_DefaultsAreValidWithOnePeer()
    {
        Assert.Empty(Valid().Validate());
    }

    [Fact]
    public void Validate_ReportsMissingExpectedSubject()
    {
        var options = Valid();
        options.Peers["node-b"].ExpectedSubject = "";

        Assert.Contains(options.Validate(), e => e.Contains("ExpectedSubject") && e.Contains("node-b"));
    }

    [Fact]
    public void Validate_ReportsRekeyLimitBelowOne()
    {
        var options = Valid();
        options.RekeyLimit = 0;

        Assert.Contains(options.Validate(), e => e.Contains("RekeyLimit"));
    }
}
