using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Msmt.Gateway.Configuration;
using Msmt.Gateway.Data;
using Msmt.Gateway.Transport;

namespace Msmt.Gateway.Outbox;

/// <summary>
/// Sends due outbound messages over MSMT and records the outcome: Accept → Sent; Reject → Failed (final);
/// no answer → Pending again with exponential backoff, until <see cref="OutboxOptions.MaxAttempts"/>.
/// </summary>
public sealed class OutboxProcessor(
    IDbContextFactory<GatewayDbContext> dbFactory,
    IMsmtTransport transport,
    IOptions<GatewayOptions> options,
    TimeProvider time,
    ILogger<OutboxProcessor> logger)
{
    /// <summary><c>min(baseDelay × 2^(attempts−1), max)</c>, for <paramref name="attempts"/> ≥ 1.</summary>
    public static TimeSpan Backoff(int attempts, TimeSpan baseDelay, TimeSpan max)
    {
        int exponent = Math.Max(0, attempts - 1);
        if (exponent >= 30)
        {
            return max;
        }

        double ticks = baseDelay.Ticks * Math.Pow(2, exponent);
        return ticks >= max.Ticks ? max : TimeSpan.FromTicks((long)ticks);
    }

    /// <summary>Returns rows left <see cref="OutboundStatus.Sending"/> by a crash to <see cref="OutboundStatus.Pending"/>.</summary>
    public async Task<int> ResetInFlightAsync(CancellationToken cancellationToken)
    {
        await using GatewayDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);
        int count = await db.OutboundMessages
            .Where(m => m.Status == OutboundStatus.Sending)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, OutboundStatus.Pending), cancellationToken);
        if (count > 0)
        {
            logger.LogWarning("Reset {Count} outbound message(s) interrupted mid-send back to Pending", count);
        }

        return count;
    }

    /// <summary>Claims up to <see cref="OutboxOptions.MaxConcurrentSends"/> due rows, highest precedence first, and sends them concurrently.</summary>
    /// <returns>The number of rows processed.</returns>
    public async Task<int> ProcessDueAsync(CancellationToken cancellationToken)
    {
        GatewayOptions settings = options.Value;
        DateTimeOffset now = time.GetUtcNow();

        List<OutboundMessage> batch;
        await using (GatewayDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            batch = await db.OutboundMessages
                .Where(m => m.Status == OutboundStatus.Pending && m.NextAttemptAt <= now)
                .OrderByDescending(m => m.Precedence)
                .ThenBy(m => m.CreatedAt)
                .Take(settings.Outbox.MaxConcurrentSends)
                .ToListAsync(cancellationToken);
            foreach (OutboundMessage message in batch)
            {
                message.Status = OutboundStatus.Sending;
            }

            await db.SaveChangesAsync(cancellationToken);
        }

        await Task.WhenAll(batch.Select(message => SendOneAsync(message, settings, cancellationToken)));
        return batch.Count;
    }

    private async Task SendOneAsync(OutboundMessage message, GatewayOptions settings, CancellationToken cancellationToken)
    {
        SendResult result;
        try
        {
            result = await transport.SendAsync(message.Destination, Encoding.UTF8.GetBytes(message.Body), settings.SendOptionsFor(message.Precedence), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // e.g. a destination removed from configuration after the row was queued
            result = new SendResult(SendOutcome.Failed, Error: ex.Message);
        }

        DateTimeOffset now = time.GetUtcNow();
        message.Attempts++;
        switch (result.Outcome)
        {
            case SendOutcome.Accepted:
                message.Status = OutboundStatus.Sent;
                message.SentAt = now;
                message.AckText = result.ResponseText;
                message.LastError = null;
                logger.LogInformation("Message {Id} to {Destination} accepted", message.Id, message.Destination);
                break;
            case SendOutcome.Rejected:
                message.Status = OutboundStatus.Failed;
                message.AckText = result.ResponseText;
                message.LastError = "Rejected by peer";
                logger.LogWarning("Message {Id} to {Destination} rejected by peer", message.Id, message.Destination);
                break;
            default:
                message.LastError = result.Error;
                if (message.Attempts >= settings.Outbox.MaxAttempts)
                {
                    message.Status = OutboundStatus.Failed;
                    logger.LogError("Message {Id} to {Destination} failed after {Attempts} attempts: {Error}", message.Id, message.Destination, message.Attempts, result.Error);
                }
                else
                {
                    message.Status = OutboundStatus.Pending;
                    message.NextAttemptAt = now + Backoff(message.Attempts, settings.Outbox.RetryBaseDelay, settings.Outbox.RetryMaxDelay);
                    logger.LogWarning("Message {Id} to {Destination} attempt {Attempts} failed, retrying at {Next}: {Error}", message.Id, message.Destination, message.Attempts, message.NextAttemptAt, result.Error);
                }

                break;
        }

        // Record the outcome even if shutdown was requested meanwhile; otherwise a delivered message would be resent.
        await using GatewayDbContext db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        db.OutboundMessages.Update(message);
        await db.SaveChangesAsync(CancellationToken.None);
    }
}
