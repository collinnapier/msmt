using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Msmt.Gateway.Configuration;
using Msmt.Gateway.Data;
using Msmt.Gateway.Transport;

namespace Msmt.Gateway.Inbound;

/// <summary>
/// Decides what happens to each received MSMT message: only configured peers may deliver; a message is stored
/// (once, duplicates are recognised) before it is accepted; a storage failure gives no answer so the sender retries.
/// </summary>
public sealed class InboundStore(
    IDbContextFactory<GatewayDbContext> dbFactory,
    IOptions<GatewayOptions> options,
    TimeProvider time,
    ILogger<InboundStore> logger)
{
    public async Task<InboundDisposition> HandleAsync(InboundEnvelope envelope, CancellationToken cancellationToken)
    {
        GatewayOptions settings = options.Value;
        string? sender = envelope.SenderSubject;
        if (sender is null || !settings.Peers.Values.Any(p => string.Equals(p.ExpectedSubject, sender, StringComparison.OrdinalIgnoreCase)))
        {
            logger.LogWarning("Rejected message from unknown sender {Sender} at {Remote}", sender ?? "(no identity)", envelope.RemoteAddress);
            return InboundDisposition.Rejected;
        }

        string hash = Convert.ToHexStringLower(SHA256.HashData(envelope.Payload));
        DateTimeOffset now = time.GetUtcNow();

        try
        {
            await using GatewayDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken);
            DateTimeOffset windowStart = now - settings.DuplicateWindow;
            bool duplicate = await db.InboundMessages.AnyAsync(
                m => m.SenderSubject == sender && m.BodySha256 == hash && m.ReceivedAt >= windowStart,
                cancellationToken);
            if (duplicate)
            {
                logger.LogInformation("Duplicate message from {Sender} ({Hash}) accepted without storing again", sender, hash);
                return InboundDisposition.Accepted;
            }

            db.InboundMessages.Add(new InboundMessage
            {
                ReceivedAt = now,
                SenderSubject = sender,
                RemoteAddress = envelope.RemoteAddress,
                Mode = envelope.Mode,
                Body = Encoding.UTF8.GetString(envelope.Payload),
                BodySha256 = hash,
            });
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Stored message from {Sender} ({Bytes} bytes)", sender, envelope.Payload.Length);
            return InboundDisposition.Accepted;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not store message from {Sender}; leaving it unanswered so the sender retries", sender);
            return InboundDisposition.Unavailable;
        }
    }
}
