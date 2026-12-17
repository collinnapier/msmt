using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Msmt.Core;
using Msmt.Gateway.Configuration;
using Msmt.Gateway.Data;

namespace Msmt.Gateway.Api;

/// <summary>Body of <c>POST /messages</c>.</summary>
public sealed record CreateMessageRequest(
    string? Destination,
    Precedence Precedence,
    string? Classification,
    string? Originator,
    string? Dtg,
    string? Body);

/// <summary>HTTP endpoints for queuing ACP-128 messages and viewing traffic. Stand-in for "another system writes to the database".</summary>
public static class MessageEndpoints
{
    private const int PageSize = 100;

    public static void MapMessageEndpoints(this WebApplication app)
    {
        RouteGroupBuilder messages = app.MapGroup("/messages");

        messages.MapPost("/", async (CreateMessageRequest request, IDbContextFactory<GatewayDbContext> dbFactory, IOptions<GatewayOptions> options, TimeProvider time) =>
        {
            Dictionary<string, string[]> errors = [];
            if (string.IsNullOrWhiteSpace(request.Destination) || !options.Value.Peers.ContainsKey(request.Destination))
            {
                errors["destination"] = [$"Unknown destination. Configured peers: {string.Join(", ", options.Value.Peers.Keys)}."];
            }

            if (string.IsNullOrWhiteSpace(request.Body))
            {
                errors["body"] = ["Body (the ACP-128 message text) is required."];
            }
            else if (Encoding.UTF8.GetByteCount(request.Body) > MsmtLimits.MaxPayloadLength)
            {
                errors["body"] = [$"Body exceeds the MSMT payload limit of {MsmtLimits.MaxPayloadLength} bytes."];
            }

            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            DateTimeOffset now = time.GetUtcNow();
            OutboundMessage message = new()
            {
                Destination = options.Value.Peers.Keys.First(k => string.Equals(k, request.Destination, StringComparison.OrdinalIgnoreCase)),
                Precedence = request.Precedence,
                Classification = request.Classification,
                Originator = request.Originator,
                Dtg = request.Dtg,
                Body = request.Body!,
                Status = OutboundStatus.Pending,
                CreatedAt = now,
                NextAttemptAt = now,
            };

            await using GatewayDbContext db = await dbFactory.CreateDbContextAsync();
            db.OutboundMessages.Add(message);
            await db.SaveChangesAsync();
            return Results.Created($"/messages/outbound/{message.Id}", message);
        });

        messages.MapGet("/outbound", async (OutboundStatus? status, IDbContextFactory<GatewayDbContext> dbFactory) =>
        {
            await using GatewayDbContext db = await dbFactory.CreateDbContextAsync();
            IQueryable<OutboundMessage> query = db.OutboundMessages.AsNoTracking();
            if (status is not null)
            {
                query = query.Where(m => m.Status == status);
            }

            return await query.OrderByDescending(m => m.Id).Take(PageSize).ToListAsync();
        });

        messages.MapGet("/outbound/{id:int}", async (int id, IDbContextFactory<GatewayDbContext> dbFactory) =>
        {
            await using GatewayDbContext db = await dbFactory.CreateDbContextAsync();
            OutboundMessage? message = await db.OutboundMessages.AsNoTracking().SingleOrDefaultAsync(m => m.Id == id);
            return message is null ? Results.NotFound() : Results.Ok(message);
        });

        messages.MapPost("/outbound/{id:int}/retry", async (int id, IDbContextFactory<GatewayDbContext> dbFactory, TimeProvider time) =>
        {
            await using GatewayDbContext db = await dbFactory.CreateDbContextAsync();
            OutboundMessage? message = await db.OutboundMessages.SingleOrDefaultAsync(m => m.Id == id);
            if (message is null)
            {
                return Results.NotFound();
            }

            if (message.Status != OutboundStatus.Failed)
            {
                return Results.Conflict(new { error = $"Only Failed messages can be retried; this one is {message.Status}." });
            }

            message.Status = OutboundStatus.Pending;
            message.Attempts = 0;
            message.NextAttemptAt = time.GetUtcNow();
            await db.SaveChangesAsync();
            return Results.Ok(message);
        });

        messages.MapGet("/inbound", async (IDbContextFactory<GatewayDbContext> dbFactory) =>
        {
            await using GatewayDbContext db = await dbFactory.CreateDbContextAsync();
            return await db.InboundMessages.AsNoTracking().OrderByDescending(m => m.Id).Take(PageSize).ToListAsync();
        });
    }
}
