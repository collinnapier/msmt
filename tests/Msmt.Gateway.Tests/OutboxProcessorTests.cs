using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Msmt.Core;
using Msmt.Gateway.Configuration;
using Msmt.Gateway.Data;
using Msmt.Gateway.Outbox;
using Msmt.Gateway.Transport;

namespace Msmt.Gateway.Tests;

public class OutboxProcessorTests
{
    private readonly TestDb db = new();
    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
    private readonly Mock<IMsmtTransport> transport = new();
    private readonly GatewayOptions options = new()
    {
        Outbox = new OutboxOptions { RetryBaseDelay = TimeSpan.FromSeconds(5), RetryMaxDelay = TimeSpan.FromMinutes(5), MaxAttempts = 3, MaxConcurrentSends = 2 },
    };

    private OutboxProcessor Processor() =>
        new(db.Factory, transport.Object, Options.Create(options), time, NullLogger<OutboxProcessor>.Instance);

    private int Queue(Precedence precedence = Precedence.Flash, string body = "MSG", TimeSpan? age = null, string destination = "node-b")
    {
        using GatewayDbContext ctx = db.Open();
        DateTimeOffset created = time.GetUtcNow() - (age ?? TimeSpan.Zero);
        OutboundMessage row = new() { Destination = destination, Precedence = precedence, Body = body, Status = OutboundStatus.Pending, CreatedAt = created, NextAttemptAt = created };
        ctx.OutboundMessages.Add(row);
        ctx.SaveChanges();
        return row.Id;
    }

    private OutboundMessage Row(int id)
    {
        using GatewayDbContext ctx = db.Open();
        return ctx.OutboundMessages.Single(m => m.Id == id);
    }

    private void TransportReturns(SendResult result) =>
        transport.Setup(t => t.SendAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<MsmtSendOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(result);

    [Fact]
    public async Task Accepted_MarksSent()
    {
        int id = Queue(Precedence.Flash, "FLASH MSG");
        TransportReturns(new SendResult(SendOutcome.Accepted, "ok"));

        Assert.Equal(1, await Processor().ProcessDueAsync(default));

        OutboundMessage row = Row(id);
        Assert.Equal(OutboundStatus.Sent, row.Status);
        Assert.Equal(1, row.Attempts);
        Assert.Equal(time.GetUtcNow(), row.SentAt);
        Assert.Equal("ok", row.AckText);
        transport.Verify(t => t.SendAsync("node-b",
            It.Is<byte[]>(b => b.SequenceEqual(Encoding.UTF8.GetBytes("FLASH MSG"))),
            It.Is<MsmtSendOptions>(o => o.Priority == 3 && o.Dscp == 46),
            It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task Rejected_IsFinal()
    {
        int id = Queue();
        TransportReturns(new SendResult(SendOutcome.Rejected, "bad format"));
        OutboxProcessor processor = Processor();

        await processor.ProcessDueAsync(default);
        time.Advance(TimeSpan.FromHours(1));
        await processor.ProcessDueAsync(default);

        OutboundMessage row = Row(id);
        Assert.Equal(OutboundStatus.Failed, row.Status);
        Assert.Equal(1, row.Attempts);
        Assert.Equal("bad format", row.AckText);
        Assert.Equal("Rejected by peer", row.LastError);
        transport.Verify(t => t.SendAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<MsmtSendOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TransientFailure_BacksOff()
    {
        int id = Queue();
        TransportReturns(new SendResult(SendOutcome.Failed, Error: "connection refused"));
        OutboxProcessor processor = Processor();

        await processor.ProcessDueAsync(default);

        OutboundMessage row = Row(id);
        Assert.Equal(OutboundStatus.Pending, row.Status);
        Assert.Equal(time.GetUtcNow() + TimeSpan.FromSeconds(5), row.NextAttemptAt);
        Assert.Equal("connection refused", row.LastError);

        Assert.Equal(0, await processor.ProcessDueAsync(default));
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, await processor.ProcessDueAsync(default));
    }

    [Theory]
    [InlineData(1, 5)]
    [InlineData(2, 10)]
    [InlineData(4, 40)]
    [InlineData(20, 300)]
    public void Backoff_DoublesAndCaps(int attempts, int expectedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), OutboxProcessor.Backoff(attempts, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task MaxAttempts_ReachedMarksFailed()
    {
        int id = Queue();
        TransportReturns(new SendResult(SendOutcome.Failed, Error: "timeout"));
        OutboxProcessor processor = Processor();

        for (int i = 0; i < 3; i++)
        {
            await processor.ProcessDueAsync(default);
            time.Advance(TimeSpan.FromMinutes(10));
        }

        OutboundMessage row = Row(id);
        Assert.Equal(OutboundStatus.Failed, row.Status);
        Assert.Equal(3, row.Attempts);
    }

    [Fact]
    public async Task ProcessDue_RespectsPrecedenceAndBatchSize()
    {
        int routine = Queue(Precedence.Routine, "R", age: TimeSpan.FromMinutes(10), destination: "node-c");
        int flash = Queue(Precedence.Flash, "F");
        int immediate = Queue(Precedence.Immediate, "I", destination: "node-d");
        TransportReturns(new SendResult(SendOutcome.Accepted));

        Assert.Equal(2, await Processor().ProcessDueAsync(default));

        Assert.Equal(OutboundStatus.Sent, Row(flash).Status);
        Assert.Equal(OutboundStatus.Sent, Row(immediate).Status);
        Assert.Equal(OutboundStatus.Pending, Row(routine).Status);
    }

    private void TransportFor(string destination, Task<SendResult> result) =>
        transport.Setup(t => t.SendAsync(destination, It.IsAny<byte[]>(), It.IsAny<MsmtSendOptions>(), It.IsAny<CancellationToken>())).Returns(result);

    private async Task WaitUntil(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not met within 5 s");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task SlowPeer_DoesNotBlockOtherDestinations()
    {
        TaskCompletionSource<SendResult> hung = new();
        TransportFor("node-c", hung.Task);
        TransportFor("node-b", Task.FromResult(new SendResult(SendOutcome.Accepted)));
        int slow = Queue(Precedence.Routine, "SLOW", destination: "node-c");
        OutboxProcessor processor = Processor();

        Assert.Equal(1, await processor.StartDueAsync(default));
        int flash = Queue(Precedence.Flash, "FLASH", destination: "node-b");
        Assert.Equal(1, await processor.StartDueAsync(default));

        await WaitUntil(() => Row(flash).Status == OutboundStatus.Sent);
        Assert.Equal(OutboundStatus.Sending, Row(slow).Status);

        hung.SetResult(new SendResult(SendOutcome.Accepted));
        await processor.WhenIdleAsync();
        Assert.Equal(OutboundStatus.Sent, Row(slow).Status);
    }

    [Fact]
    public async Task OnlyOneSendPerDestinationAtATime()
    {
        TaskCompletionSource<SendResult> hung = new();
        TransportFor("node-c", hung.Task);
        TransportFor("node-b", Task.FromResult(new SendResult(SendOutcome.Accepted)));
        Queue(Precedence.Flash, "C1", destination: "node-c");
        Queue(Precedence.Flash, "C2", destination: "node-c");
        Queue(Precedence.Routine, "B1", destination: "node-b");
        OutboxProcessor processor = Processor();

        Assert.Equal(2, await processor.StartDueAsync(default));
        Assert.Equal(0, await processor.StartDueAsync(default)); // node-c busy; node-b may still hold its slot or be done

        transport.Verify(t => t.SendAsync("node-c", It.IsAny<byte[]>(), It.IsAny<MsmtSendOptions>(), It.IsAny<CancellationToken>()), Times.Once);
        hung.SetResult(new SendResult(SendOutcome.Accepted));
        await processor.WhenIdleAsync();
        Assert.Equal(1, await processor.ProcessDueAsync(default)); // C2 once node-c is free
    }

    [Fact]
    public async Task OrphanedSendingRow_IsResentWithoutRestart()
    {
        int id = Queue();
        using (GatewayDbContext ctx = db.Open())
        {
            ctx.OutboundMessages.Single(m => m.Id == id).Status = OutboundStatus.Sending;
            ctx.SaveChanges();
        }

        TransportReturns(new SendResult(SendOutcome.Accepted));

        Assert.Equal(1, await Processor().ProcessDueAsync(default));
        Assert.Equal(OutboundStatus.Sent, Row(id).Status);
    }

    [Fact]
    public async Task ResetInFlight_ResetsSendingRows()
    {
        int id = Queue();
        using (GatewayDbContext ctx = db.Open())
        {
            ctx.OutboundMessages.Single(m => m.Id == id).Status = OutboundStatus.Sending;
            ctx.SaveChanges();
        }

        Assert.Equal(1, await Processor().ResetInFlightAsync(default));
        Assert.Equal(OutboundStatus.Pending, Row(id).Status);
    }
}
