using Msmt.Gateway.Configuration;

namespace Msmt.Gateway.Data;

public enum OutboundStatus
{
    Pending,
    Sending,
    Sent,
    Failed,
}

/// <summary>An ACP-128 message queued for sending to a peer over MSMT.</summary>
public sealed class OutboundMessage
{
    public int Id { get; set; }

    /// <summary>Key into <c>Gateway:Peers</c>.</summary>
    public string Destination { get; set; } = "";

    public Precedence Precedence { get; set; }

    public string? Classification { get; set; }

    public string? Originator { get; set; }

    /// <summary>Date-time group, as given.</summary>
    public string? Dtg { get; set; }

    /// <summary>Full ACP-128 message text; sent verbatim as UTF-8.</summary>
    public string Body { get; set; } = "";

    public OutboundStatus Status { get; set; }

    public int Attempts { get; set; }

    public DateTimeOffset NextAttemptAt { get; set; }

    public string? LastError { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? SentAt { get; set; }

    /// <summary>Payload returned with the peer's Accept or Reject, decoded as UTF-8.</summary>
    public string? AckText { get; set; }
}
