using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Msmt.Gateway.Configuration;

namespace Msmt.Gateway.Tests;

/// <summary>One in-process gateway: HTTP API on a TestServer, MSMT listener on a real port.</summary>
public sealed class TestNode : IAsyncDisposable
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private readonly WebApplication app;

    private TestNode(WebApplication app)
    {
        this.app = app;
        Client = app.GetTestClient();
    }

    public HttpClient Client { get; }

    /// <summary>Starts a node named <paramref name="node"/> on <paramref name="port"/> whose only peer is <paramref name="peer"/> on <paramref name="peerPort"/>.</summary>
    /// <param name="certsDir">Directory of generate-certs output; defaults to the shared test certificates.</param>
    /// <param name="useCrl">Configures the directory's <c>ca.crl.pem</c> as this node's CRL.</param>
    /// <param name="extraSettings">Configuration overrides, e.g. <c>Gateway:RequireFips</c>.</param>
    public static async Task<TestNode> StartAsync(string node, int port, string peer, int peerPort, TransportMode mode, int rekeyLimit = 1, string? expectedPeerSubject = null,
        string? certsDir = null, bool useCrl = false, IReadOnlyDictionary<string, string?>? extraSettings = null)
    {
        string dir = certsDir ?? TestCerts.Instance.Dir;
        string Cert(string file) => Path.Combine(dir, file);
        string db = Path.Combine(Path.GetTempPath(), "msmt-gateway-tests", "db", $"{node}-{Guid.NewGuid():N}.db");
        Directory.CreateDirectory(Path.GetDirectoryName(db)!);

        Dictionary<string, string?> settings = new()
        {
            ["Gateway:NodeName"] = node,
            ["Gateway:Mode"] = mode.ToString(),
            ["Gateway:RekeyLimit"] = rekeyLimit.ToString(),
            ["Gateway:ListenPort"] = port.ToString(),
            ["Gateway:RequireFullyQualifiedHostname"] = "false",
            ["Gateway:Certificate:CertPem"] = Cert(node + ".pem"),
            ["Gateway:Certificate:KeyPem"] = Cert(node + ".key"),
            ["Gateway:Certificate:CaPem"] = Cert("ca.pem"),
            ["Gateway:Database"] = $"Data Source={db};Pooling=False",
            [$"Gateway:Peers:{peer}:Host"] = "127.0.0.1",
            [$"Gateway:Peers:{peer}:Port"] = peerPort.ToString(),
            [$"Gateway:Peers:{peer}:ServerName"] = "localhost",
            [$"Gateway:Peers:{peer}:ExpectedSubject"] = expectedPeerSubject ?? "CN=" + peer,
            ["Gateway:Outbox:PollInterval"] = "00:00:00.200",
            ["Gateway:Outbox:RetryBaseDelay"] = "00:00:00.500",
            ["Gateway:Outbox:RetryMaxDelay"] = "00:00:02",
            ["Gateway:Timeouts:Handshake"] = "00:00:05",
            ["Gateway:Timeouts:Stall"] = "00:00:05",
            ["Gateway:Timeouts:Response"] = "00:00:03",
        };
        if (useCrl)
        {
            settings["Gateway:Certificate:CrlPem:0"] = Cert("ca.crl.pem");
        }

        foreach ((string key, string? value) in extraSettings ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        WebApplication app = GatewayApp.Create(["--environment", "Testing"], builder =>
        {
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Logging.SetMinimumLevel(LogLevel.Warning);
        });
        await app.StartAsync();
        return new TestNode(app);
    }

    public async Task<JsonElement> PostMessageAsync(string destination, string body, string precedence = "Routine")
    {
        HttpResponseMessage response = await Client.PostAsJsonAsync("/messages", new { destination, precedence, classification = "UNCLAS", body }, Json);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(Json);
    }

    public async Task<JsonElement> GetJsonAsync(string path) => await Client.GetFromJsonAsync<JsonElement>(path, Json);

    /// <summary>Polls <paramref name="path"/> until <paramref name="condition"/> holds or <paramref name="timeout"/> passes.</summary>
    public async Task<JsonElement> WaitForAsync(string path, Func<JsonElement, bool> condition, TimeSpan? timeout = null)
    {
        DateTime deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
        JsonElement last;
        do
        {
            last = await GetJsonAsync(path);
            if (condition(last))
            {
                return last;
            }

            await Task.Delay(100);
        }
        while (DateTime.UtcNow < deadline);

        throw new TimeoutException($"Condition on {path} not met; last response: {last}");
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
    }
}
