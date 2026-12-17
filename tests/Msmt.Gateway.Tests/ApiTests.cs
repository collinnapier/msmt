using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Msmt.Core;
using Msmt.Gateway.Configuration;

namespace Msmt.Gateway.Tests;

public sealed class ApiTests : IAsyncLifetime
{
    private TestNode node = null!;

    public async Task InitializeAsync() =>
        node = await TestNode.StartAsync("node-a", TestNetwork.FreePort(), "node-b", TestNetwork.FreePort(), TransportMode.Message);

    public async Task DisposeAsync() => await node.DisposeAsync();

    [Theory]
    [InlineData("node-z", "HELLO")]
    [InlineData("node-b", "")]
    [InlineData("node-b", "   ")]
    [InlineData("node-b", null)]
    public async Task Post_InvalidRequests_Return400(string destination, string? body)
    {
        HttpResponseMessage response = await node.Client.PostAsJsonAsync("/messages", new { destination, precedence = "Routine", body }, TestNode.Json);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, (await node.GetJsonAsync("/messages/outbound")).GetArrayLength());
    }

    [Fact]
    public async Task Post_OversizedBody_Returns400()
    {
        string body = new('X', MsmtLimits.MaxPayloadLength + 1);

        HttpResponseMessage response = await node.Client.PostAsJsonAsync("/messages", new { destination = "node-b", precedence = "Routine", body }, TestNode.Json);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, (await node.GetJsonAsync("/messages/outbound")).GetArrayLength());
    }

    [Fact]
    public async Task Post_QueuesPendingMessage()
    {
        HttpResponseMessage response = await node.Client.PostAsJsonAsync("/messages", new { destination = "node-b", precedence = "Flash", dtg = "161200Z DEC 26", body = "TEST" }, TestNode.Json);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        JsonElement created = await response.Content.ReadFromJsonAsync<JsonElement>(TestNode.Json);
        int id = created.GetProperty("id").GetInt32();
        Assert.Equal($"/messages/outbound/{id}", response.Headers.Location!.OriginalString);
        Assert.Equal("Flash", created.GetProperty("precedence").GetString());
        Assert.Equal("161200Z DEC 26", created.GetProperty("dtg").GetString());

        JsonElement fetched = await node.GetJsonAsync($"/messages/outbound/{id}");
        Assert.Equal("TEST", fetched.GetProperty("body").GetString());
    }

    [Fact]
    public async Task Retry_OnlyForFailed()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await node.Client.PostAsync("/messages/outbound/9999/retry", null)).StatusCode);

        JsonElement created = await node.PostMessageAsync("node-b", "TEST");
        int id = created.GetProperty("id").GetInt32();

        Assert.Equal(HttpStatusCode.Conflict, (await node.Client.PostAsync($"/messages/outbound/{id}/retry", null)).StatusCode);
    }

    [Fact]
    public async Task Get_UnknownOutbound_Returns404()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await node.Client.GetAsync("/messages/outbound/9999")).StatusCode);
    }

    [Fact]
    public async Task Root_ServesTestConsolePage()
    {
        HttpResponseMessage response = await node.Client.GetAsync("/");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType!.MediaType);
        string html = await response.Content.ReadAsStringAsync();
        Assert.Contains("<title>MSMT message console</title>", html);
        Assert.Contains("/messages/inbound", html);
    }

    [Fact]
    public async Task Node_ReportsIdentityWithoutContactingPeers()
    {
        JsonElement info = await node.GetJsonAsync("/node");

        Assert.Equal("node-a", info.GetProperty("node").GetString());
        Assert.Equal("Message", info.GetProperty("mode").GetString());
        Assert.Equal(1, info.GetProperty("rekeyLimit").GetInt32());
        Assert.Equal(["node-b"], info.GetProperty("peers").EnumerateArray().Select(p => p.GetString()!).ToArray());
        Assert.Equal(["Routine", "Priority", "Immediate", "Flash", "FlashOverride"], info.GetProperty("precedences").EnumerateArray().Select(p => p.GetString()!).ToArray());
    }

    [Fact]
    public async Task Health_ReportsNodeAndPeers()
    {
        JsonElement health = await node.GetJsonAsync("/health");

        Assert.Equal("node-a", health.GetProperty("node").GetString());
        Assert.Equal("Message", health.GetProperty("mode").GetString());
        Assert.True(health.GetProperty("listening").GetInt32() > 0);
        Assert.Equal("unreachable", health.GetProperty("peers").GetProperty("node-b").GetString());
    }
}
