using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Msmt.Gateway.Configuration;
using Msmt.Gateway.Data;
using Msmt.Gateway.Inbound;
using Msmt.Gateway.Transport;

namespace Msmt.Gateway.Tests;

public class InboundStoreTests
{
    private const string Acp128 = "ZNR UUUUU\nRR ABC\nDE XYZ 001 3501200\nZNR UUUUU\nR 151200Z DEC 26\nFM NODE B\nTO NODE A\nBT\nUNCLAS\nTEST MESSAGE\nBT\n#0001\nNNNN";

    private readonly TestDb db = new();
    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
    private readonly GatewayOptions options = new()
    {
        Peers = { ["node-b"] = new PeerOptions { Host = "127.0.0.1", Port = 5002, ServerName = "localhost", ExpectedSubject = "CN=node-b" } },
    };

    private InboundStore Store(IDbContextFactory<GatewayDbContext>? factory = null) =>
        new(factory ?? db.Factory, Options.Create(options), time, NullLogger<InboundStore>.Instance);

    private static InboundEnvelope Envelope(string? subject, byte[]? payload = null) =>
        new(subject, "127.0.0.1:49152", TransportMode.Message, payload ?? Encoding.UTF8.GetBytes(Acp128));

    [Fact]
    public async Task KnownSender_IsStoredAndAccepted()
    {
        InboundDisposition result = await Store().HandleAsync(Envelope("CN=node-b"), default);

        Assert.Equal(InboundDisposition.Accepted, result);
        using GatewayDbContext ctx = db.Open();
        InboundMessage row = Assert.Single(ctx.InboundMessages);
        Assert.Equal(Acp128, row.Body);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Acp128))), row.BodySha256);
        Assert.Equal(time.GetUtcNow(), row.ReceivedAt);
        Assert.Equal("CN=node-b", row.SenderSubject);
        Assert.Equal("127.0.0.1:49152", row.RemoteAddress);
        Assert.Equal(TransportMode.Message, row.Mode);
    }

    [Fact]
    public async Task SubjectMatch_IsCaseInsensitive()
    {
        Assert.Equal(InboundDisposition.Accepted, await Store().HandleAsync(Envelope("cn=NODE-B"), default));
    }

    [Fact]
    public async Task UnknownSender_IsRejectedAndNotStored()
    {
        Assert.Equal(InboundDisposition.Rejected, await Store().HandleAsync(Envelope("CN=intruder"), default));
        using GatewayDbContext ctx = db.Open();
        Assert.Empty(ctx.InboundMessages);
    }

    [Fact]
    public async Task NullSender_IsRejected()
    {
        Assert.Equal(InboundDisposition.Rejected, await Store().HandleAsync(Envelope(null), default));
    }

    [Fact]
    public async Task Duplicate_WithinWindow_AcceptedButNotStoredTwice()
    {
        InboundStore store = Store();
        Assert.Equal(InboundDisposition.Accepted, await store.HandleAsync(Envelope("CN=node-b"), default));
        time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(InboundDisposition.Accepted, await store.HandleAsync(Envelope("CN=node-b"), default));

        using GatewayDbContext ctx = db.Open();
        Assert.Single(ctx.InboundMessages);
    }

    [Fact]
    public async Task Duplicate_AfterWindow_StoredAgain()
    {
        InboundStore store = Store();
        await store.HandleAsync(Envelope("CN=node-b"), default);
        time.Advance(TimeSpan.FromHours(25));
        await store.HandleAsync(Envelope("CN=node-b"), default);

        using GatewayDbContext ctx = db.Open();
        Assert.Equal(2, ctx.InboundMessages.Count());
    }

    [Fact]
    public async Task InvalidUtf8_IsStoredLossily()
    {
        byte[] payload = [0xFF, 0xFE, 0x41];

        Assert.Equal(InboundDisposition.Accepted, await Store().HandleAsync(Envelope("CN=node-b", payload), default));

        using GatewayDbContext ctx = db.Open();
        InboundMessage row = Assert.Single(ctx.InboundMessages);
        Assert.EndsWith("A", row.Body);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(payload)), row.BodySha256);
    }

    [Fact]
    public async Task DatabaseFailure_ReturnsUnavailable()
    {
        var factory = new Mock<IDbContextFactory<GatewayDbContext>>();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("disk full"));
        factory.Setup(f => f.CreateDbContext()).Throws(new InvalidOperationException("disk full"));

        Assert.Equal(InboundDisposition.Unavailable, await Store(factory.Object).HandleAsync(Envelope("CN=node-b"), default));
    }
}
