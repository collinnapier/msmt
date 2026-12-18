using System.Text.Json;
using Msmt.Gateway.Certificates;
using Msmt.Gateway.Configuration;

namespace Msmt.Gateway.Tests;

public sealed class EndToEndTests : IAsyncLifetime
{
    private const string Acp128ToB = "ZNR UUUUU\nRR NODEB\nDE NODEA 001 3501200\nZNR UUUUU\nO 161200Z DEC 26\nFM NODE A\nTO NODE B\nBT\nUNCLAS\nSUBJ: E2E A TO B\nBT\n#0001\nNNNN";
    private const string Acp128ToA = "ZNR UUUUU\nRR NODEA\nDE NODEB 001 3501201\nZNR UUUUU\nR 161201Z DEC 26\nFM NODE B\nTO NODE A\nBT\nUNCLAS\nSUBJ: E2E B TO A\nBT\n#0001\nNNNN";

    private readonly List<TestNode> nodes = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (TestNode node in nodes)
        {
            await node.DisposeAsync();
        }
    }

    private async Task<TestNode> Start(string node, int port, string peer, int peerPort, TransportMode mode, int rekeyLimit = 1, string? expectedPeerSubject = null, string? certsDir = null, bool useCrl = false)
    {
        TestNode started = await TestNode.StartAsync(node, port, peer, peerPort, mode, rekeyLimit, expectedPeerSubject, certsDir, useCrl);
        nodes.Add(started);
        return started;
    }

    private static Func<JsonElement, bool> RowStatus(int id, string status) =>
        row => row.GetProperty("id").GetInt32() == id && row.GetProperty("status").GetString() == status;

    private static Func<JsonElement, bool> InboundContains(string body, string sender) =>
        rows => rows.EnumerateArray().Any(r => r.GetProperty("body").GetString() == body && r.GetProperty("senderSubject").GetString() == sender);

    [Theory]
    [InlineData(TransportMode.Message, 1)]
    [InlineData(TransportMode.Message, 5)]
    [InlineData(TransportMode.Session, 1)]
    public async Task Delivers_AtoB_and_BtoA(TransportMode mode, int rekeyLimit)
    {
        int portA = TestNetwork.FreePort(), portB = TestNetwork.FreePort();
        TestNode a = await Start("node-a", portA, "node-b", portB, mode, rekeyLimit);
        TestNode b = await Start("node-b", portB, "node-a", portA, mode, rekeyLimit);

        int toB = (await a.PostMessageAsync("node-b", Acp128ToB, "Immediate")).GetProperty("id").GetInt32();
        int toA = (await b.PostMessageAsync("node-a", Acp128ToA)).GetProperty("id").GetInt32();

        JsonElement sentToB = await a.WaitForAsync($"/messages/outbound/{toB}", RowStatus(toB, "Sent"));
        await b.WaitForAsync("/messages/inbound", InboundContains(Acp128ToB, "CN=node-a"));
        await b.WaitForAsync($"/messages/outbound/{toA}", RowStatus(toA, "Sent"));
        await a.WaitForAsync("/messages/inbound", InboundContains(Acp128ToA, "CN=node-b"));

        Assert.Equal(1, sentToB.GetProperty("attempts").GetInt32());
        Assert.Equal(1, (await b.GetJsonAsync("/messages/inbound")).GetArrayLength());
    }

    [Fact]
    public async Task PeerOffline_DeliveredWhenItStarts()
    {
        int portA = TestNetwork.FreePort(), portB = TestNetwork.FreePort();
        TestNode a = await Start("node-a", portA, "node-b", portB, TransportMode.Message);

        int id = (await a.PostMessageAsync("node-b", Acp128ToB)).GetProperty("id").GetInt32();
        await a.WaitForAsync($"/messages/outbound/{id}", row => row.GetProperty("status").GetString() == "Pending" && row.GetProperty("attempts").GetInt32() >= 1);

        TestNode b = await Start("node-b", portB, "node-a", portA, TransportMode.Message);

        await a.WaitForAsync($"/messages/outbound/{id}", RowStatus(id, "Sent"));
        await b.WaitForAsync("/messages/inbound", InboundContains(Acp128ToB, "CN=node-a"));
    }

    [Fact]
    public async Task RevokedPeer_IsRejected()
    {
        string certs = Path.Combine(Path.GetTempPath(), "msmt-gateway-tests", "revoked-" + Guid.NewGuid().ToString("N"));
        DevCertificateGenerator.Generate(certs, ["node-a", "node-b"], force: false, revoke: ["node-a"]);
        int portA = TestNetwork.FreePort(), portB = TestNetwork.FreePort();
        TestNode a = await Start("node-a", portA, "node-b", portB, TransportMode.Message, certsDir: certs, useCrl: true);
        TestNode b = await Start("node-b", portB, "node-a", portA, TransportMode.Message, certsDir: certs, useCrl: true);

        int id = (await a.PostMessageAsync("node-b", Acp128ToB)).GetProperty("id").GetInt32();

        JsonElement row = await a.WaitForAsync($"/messages/outbound/{id}", r => r.GetProperty("attempts").GetInt32() >= 1);
        Assert.NotEqual("Sent", row.GetProperty("status").GetString());
        Assert.Contains("revoked", row.GetProperty("lastError").GetString());
        Assert.Equal(0, (await b.GetJsonAsync("/messages/inbound")).GetArrayLength());
    }

    [Fact]
    public async Task UnknownSender_FailsWithoutRetry()
    {
        int portA = TestNetwork.FreePort(), portB = TestNetwork.FreePort();
        TestNode a = await Start("node-a", portA, "node-b", portB, TransportMode.Message);
        TestNode b = await Start("node-b", portB, "node-a", portA, TransportMode.Message, expectedPeerSubject: "CN=someone-else");

        int id = (await a.PostMessageAsync("node-b", Acp128ToB)).GetProperty("id").GetInt32();

        JsonElement row = await a.WaitForAsync($"/messages/outbound/{id}", RowStatus(id, "Failed"));
        Assert.Equal(1, row.GetProperty("attempts").GetInt32());
        Assert.Equal("Rejected by peer", row.GetProperty("lastError").GetString());
        Assert.Equal(0, (await b.GetJsonAsync("/messages/inbound")).GetArrayLength());
    }
}
