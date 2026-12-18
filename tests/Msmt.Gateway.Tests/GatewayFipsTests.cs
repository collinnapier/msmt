using System.Text.Json;
using Msmt.Core;
using Msmt.Gateway.Configuration;

namespace Msmt.Gateway.Tests;

public sealed class GatewayFipsTests
{
    private static readonly Dictionary<string, string?> RequireFips = new() { ["Gateway:RequireFips"] = "true" };

    [NonFipsOnlyFact]
    public async Task Startup_RequireFipsWithoutFips_Fails()
    {
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TestNode.StartAsync("node-a", TestNetwork.FreePort(), "node-b", TestNetwork.FreePort(), TransportMode.Message, extraSettings: RequireFips));

        Assert.Contains("RequireFips", error.Message);
        Assert.Contains("OPENSSL_CONF", error.Message);
    }

    [FipsOnlyFact]
    public async Task Startup_RequireFipsWithFips_Starts()
    {
        await using TestNode node = await TestNode.StartAsync("node-a", TestNetwork.FreePort(), "node-b", TestNetwork.FreePort(), TransportMode.Message, extraSettings: RequireFips);

        Assert.True((await node.GetJsonAsync("/node")).GetProperty("fips").GetBoolean());
    }

    [Fact]
    public async Task Node_ReportsFipsStateAndOpenSslVersion()
    {
        await using TestNode node = await TestNode.StartAsync("node-a", TestNetwork.FreePort(), "node-b", TestNetwork.FreePort(), TransportMode.Message);

        JsonElement info = await node.GetJsonAsync("/node");

        Assert.Equal(MsmtFips.IsEnabled, info.GetProperty("fips").GetBoolean());
        Assert.StartsWith("3.", info.GetProperty("openSsl").GetString());
    }
}
