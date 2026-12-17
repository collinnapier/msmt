using System.Collections.Concurrent;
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
/// <remarks>
/// Sends run in a pool of <see cref="OutboxOptions.MaxConcurrentSends"/> slots, with at most one send per destination
/// at a time, so a slow or unreachable peer holds one slot and never delays traffic to other peers.
/// </remarks>
public sealed class OutboxProcessor(
    IDbContextFactory<GatewayDbContext> dbFactory,
    IMsmtTransport transport,
    IOptions<GatewayOptions> options,
    TimeProvider time,
    ILogger<OutboxProcessor> logger)
{
    private const int SaveAttempts = 3;

    private readonly SemaphoreSlim claimLock = new(1, 1);
    private readonly ConcurrentDictionary<int, Task> inFlight = new();
    private readonly ConcurrentDictionary<string, byte> busyDestinations = new(StringComparer.OrdinalIgnoreCase);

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

    /// <summary>
    /// Returns rows marked <see cref="OutboundStatus.Sending"/> that this process is not sending (left by a crash, or
    /// by an outcome that could not be saved) to <see cref="OutboundStatus.Pending"/>.
    /// </summary>
    public async Task<int> ResetInFlightAsync(CancellationToken cancellationToken)
    {
        await claimLock.WaitAsync(cancellationToken);
        try
        {
            await using GatewayDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);
            return await ResetOrphansAsync(db, cancellationToken);
        }
        finally
        {
            claimLock.Release();
        }
    }

    /// <summary>
    /// Claims due rows into free send slots — highest precedence first, at most one per destination, skipping
    /// destinations with a send in flight — and starts sending them without waiting for the outcome.
    /// </summary>
    /// <returns>The number of sends started.</returns>
    public async Task<int> StartDueAsync(CancellationToken cancellationToken)
    {
        GatewayOptions settings = options.Value;
        await claimLock.WaitAsync(cancellationToken);
        try
        {
            await using GatewayDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);
            await ResetOrphansAsync(db, cancellationToken);

            int free = settings.Outbox.MaxConcurrentSends - inFlight.Count;
            if (free <= 0)
            {
                return 0;
            }

            DateTimeOffset now = time.GetUtcNow();
            List<string> busy = [.. busyDestinations.Keys];
            IQueryable<OutboundMessage> due = db.OutboundMessages
                .Where(m => m.Status == OutboundStatus.Pending && m.NextAttemptAt <= now && !busy.Contains(m.Destination));

            List<string> destinations = await due.Select(m => m.Destination).Distinct().ToListAsync(cancellationToken);
            List<OutboundMessage> heads = [];
            foreach (string destination in destinations)
            {
                OutboundMessage? head = await due
                    .Where(m => m.Destination == destination)
                    .OrderByDescending(m => m.Precedence)
                    .ThenBy(m => m.CreatedAt)
                    .FirstOrDefaultAsync(cancellationToken);
                if (head is not null)
                {
                    heads.Add(head);
                }
            }

            List<OutboundMessage> batch = [.. heads.OrderByDescending(m => m.Precedence).ThenBy(m => m.CreatedAt).Take(free)];
            foreach (OutboundMessage message in batch)
            {
                message.Status = OutboundStatus.Sending;
            }

            await db.SaveChangesAsync(cancellationToken);

            foreach (OutboundMessage message in batch)
            {
                // Register before starting, so the send cannot finish and unregister before it was registered.
                busyDestinations[message.Destination] = 0;
                inFlight[message.Id] = Task.CompletedTask;
                Task send = Task.Run(() => RunSendAsync(message, settings, cancellationToken), CancellationToken.None);
                inFlight.TryUpdate(message.Id, send, Task.CompletedTask);
            }

            return batch.Count;
        }
        finally
        {
            claimLock.Release();
        }
    }

    /// <summary>Completes once no send is in flight.</summary>
    public async Task WhenIdleAsync()
    {
        while (!inFlight.IsEmpty)
        {
            await Task.WhenAll(inFlight.Values);
            await Task.Yield();
        }
    }

    /// <summary>Starts every send that fits (see <see cref="StartDueAsync"/>) and waits for all sends to finish.</summary>
    /// <returns>The number of sends started.</returns>
    public async Task<int> ProcessDueAsync(CancellationToken cancellationToken)
    {
        int started = await StartDueAsync(cancellationToken);
        await WhenIdleAsync();
        return started;
    }

    private async Task<int> ResetOrphansAsync(GatewayDbContext db, CancellationToken cancellationToken)
    {
        List<int> sending = [.. inFlight.Keys];
        int count = await db.OutboundMessages
            .Where(m => m.Status == OutboundStatus.Sending && !sending.Contains(m.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, OutboundStatus.Pending), cancellationToken);
        if (count > 0)
        {
            logger.LogWarning("Reset {Count} outbound message(s) left in Sending back to Pending", count);
        }

        return count;
    }

    private async Task RunSendAsync(OutboundMessage message, GatewayOptions settings, CancellationToken cancellationToken)
    {
        try
        {
            await SendOneAsync(message, settings, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down: the row stays Sending and is reset to Pending on the next start.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not record the outcome of message {Id}; it will be re-queued", message.Id);
        }
        finally
        {
            inFlight.TryRemove(message.Id, out _);
            busyDestinations.TryRemove(message.Destination, out _);
        }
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
        // If every attempt fails the row stays Sending and the next cycle re-queues it (the receiver deduplicates).
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await using GatewayDbContext db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
                db.OutboundMessages.Update(message);
                await db.SaveChangesAsync(CancellationToken.None);
                return;
            }
            catch (Exception ex) when (attempt < SaveAttempts && ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Saving the outcome of message {Id} failed (attempt {Attempt}); retrying", message.Id, attempt);
                await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), CancellationToken.None);
            }
        }
    }
}
