using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Msmt.Core;
using Msmt.Gateway.Configuration;
using Msmt.Gateway.Transport;

namespace Msmt.Gateway.Tests;

public sealed class TransportTests : IAsyncLifetime
{
    private readonly List<IMsmtTransport> transports = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (IMsmtTransport transport in transports)
        {
            await transport.DisposeAsync();
        }
    }

    private sealed record Pair(IMsmtTransport A, IMsmtTransport? B, ConcurrentQueue<InboundEnvelope> ReceivedByA, ConcurrentQueue<InboundEnvelope> ReceivedByB);

    private Pair Start(TransportMode mode, int rekeyLimit, InboundDisposition bAnswers = InboundDisposition.Accepted, bool startB = true, Action<GatewayOptions>? tweak = null)
    {
        int portA = TestNetwork.FreePort(), portB = TestNetwork.FreePort();
        GatewayOptions a = TestNetwork.NodeOptions("node-a", portA, "node-b", portB, mode, rekeyLimit);
        GatewayOptions b = TestNetwork.NodeOptions("node-b", portB, "node-a", portA, mode, rekeyLimit);
        tweak?.Invoke(a);
        tweak?.Invoke(b);

        ConcurrentQueue<InboundEnvelope> receivedByA = new(), receivedByB = new();
        IMsmtTransport transportA = MsmtTransportFactory.Create(a, NullLoggerFactory.Instance);
        transports.Add(transportA);
        transportA.Start((e, _) => { receivedByA.Enqueue(e); return Task.FromResult(InboundDisposition.Accepted); });

        IMsmtTransport? transportB = null;
        if (startB)
        {
            transportB = MsmtTransportFactory.Create(b, NullLoggerFactory.Instance);
            transports.Add(transportB);
            transportB.Start((e, _) => { receivedByB.Enqueue(e); return Task.FromResult(bAnswers); });
        }

        return new Pair(transportA, transportB, receivedByA, receivedByB);
    }

    private static Task<SendResult> Send(IMsmtTransport from, string to, string body) =>
        from.SendAsync(to, Encoding.UTF8.GetBytes(body), new MsmtSendOptions { Priority = 1, Dscp = 26 }, default);

    [Theory]
    [InlineData(TransportMode.Message, 1)]
    [InlineData(TransportMode.Message, 5)]
    [InlineData(TransportMode.Session, 1)]
    public async Task Send_AcceptedByPeer(TransportMode mode, int rekeyLimit)
    {
        Pair pair = Start(mode, rekeyLimit);

        SendResult first = await Send(pair.A, "node-b", "HELLO 1");
        SendResult second = await Send(pair.A, "node-b", "HELLO 2");

        Assert.Equal(SendOutcome.Accepted, first.Outcome);
        Assert.Equal(SendOutcome.Accepted, second.Outcome);
        Assert.Equal(2, pair.ReceivedByB.Count);
        InboundEnvelope envelope = pair.ReceivedByB.First();
        Assert.Equal("CN=node-a", envelope.SenderSubject);
        Assert.Equal("HELLO 1", Encoding.UTF8.GetString(envelope.Payload));
        Assert.Equal(mode, envelope.Mode);
        Assert.Equal(new[] { "node-b" }, (await pair.A.GetPeerHealthAsync(default)).Keys);
    }

    [Fact]
    public async Task Send_BothDirections_Session()
    {
        Pair pair = Start(TransportMode.Session, 1);

        Assert.Equal(SendOutcome.Accepted, (await Send(pair.A, "node-b", "A TO B")).Outcome);
        Assert.Equal(SendOutcome.Accepted, (await Send(pair.B!, "node-a", "B TO A")).Outcome);

        Assert.Equal("CN=node-b", Assert.Single(pair.ReceivedByA).SenderSubject);
        Assert.Equal("CN=node-a", Assert.Single(pair.ReceivedByB).SenderSubject);
    }

    [Theory]
    [InlineData(TransportMode.Message, 1)]
    [InlineData(TransportMode.Session, 1)]
    public async Task Send_RejectedByPeer(TransportMode mode, int rekeyLimit)
    {
        Pair pair = Start(mode, rekeyLimit, InboundDisposition.Rejected);

        Assert.Equal(SendOutcome.Rejected, (await Send(pair.A, "node-b", "BAD")).Outcome);
    }

    [Theory]
    [InlineData(TransportMode.Message, 1)]
    [InlineData(TransportMode.Session, 1)]
    public async Task Send_Unavailable_IsRetryableFailure(TransportMode mode, int rekeyLimit)
    {
        Pair pair = Start(mode, rekeyLimit, InboundDisposition.Unavailable);

        SendResult result = await Send(pair.A, "node-b", "DB DOWN");

        Assert.Equal(SendOutcome.Failed, result.Outcome);
        Assert.False(string.IsNullOrEmpty(result.Error));
    }

    [Theory]
    [InlineData(TransportMode.Message, 1)]
    [InlineData(TransportMode.Session, 1)]
    public async Task Send_PeerDown_Fails(TransportMode mode, int rekeyLimit)
    {
        Pair pair = Start(mode, rekeyLimit, startB: false);

        Assert.Equal(SendOutcome.Failed, (await Send(pair.A, "node-b", "ANYONE?")).Outcome);
    }

    [Fact]
    public async Task Session_PeerPresentingUnexpectedIdentity_IsNotSentTo()
    {
        Pair pair = Start(TransportMode.Session, 1, tweak: o =>
        {
            if (o.NodeName == "node-a")
            {
                o.Peers["node-b"].ExpectedSubject = "CN=someone-else";
            }
        });

        SendResult result = await Send(pair.A, "node-b", "SECRET");

        Assert.Equal(SendOutcome.Failed, result.Outcome);
        Assert.Contains("CN=node-b", result.Error);
        Assert.Empty(pair.ReceivedByB);
    }

    [Fact]
    public async Task Send_UnknownPeer_Throws()
    {
        Pair pair = Start(TransportMode.Message, 1, startB: false);

        await Assert.ThrowsAsync<ArgumentException>(() => Send(pair.A, "node-z", "X"));
    }

    [Fact]
    public async Task Session_ReconnectsAfterLifetime()
    {
        Pair pair = Start(TransportMode.Session, 1, tweak: o => o.Session = new SessionOptions { Lifetime = TimeSpan.FromSeconds(2), MaximumLifetime = TimeSpan.FromSeconds(2) });

        Assert.Equal(SendOutcome.Accepted, (await Send(pair.A, "node-b", "BEFORE")).Outcome);
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.Equal(SendOutcome.Accepted, (await Send(pair.A, "node-b", "AFTER")).Outcome);

        Assert.Equal(2, pair.ReceivedByB.Count);
    }

    [Fact]
    public async Task Health_MessageMode_ReportsReachable()
    {
        Pair pair = Start(TransportMode.Message, 1);

        IReadOnlyDictionary<string, string> health = await pair.A.GetPeerHealthAsync(default);

        Assert.Equal("reachable", health["node-b"]);
    }

    [Fact]
    public async Task Health_SessionMode_ReportsConnectionState()
    {
        Pair pair = Start(TransportMode.Session, 1);
        Assert.Equal("disconnected", (await pair.A.GetPeerHealthAsync(default))["node-b"]);

        await Send(pair.A, "node-b", "HI");

        Assert.Equal("connected", (await pair.A.GetPeerHealthAsync(default))["node-b"]);
    }

    [Fact]
    public void Start_ReportsListeningPort()
    {
        Pair pair = Start(TransportMode.Message, 1, startB: false);

        Assert.True(pair.A.ListeningPort > 0);
    }
}
