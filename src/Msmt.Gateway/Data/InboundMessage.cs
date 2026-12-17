using Msmt.Gateway.Configuration;

namespace Msmt.Gateway.Data;

/// <summary>An ACP-128 message received from a peer over MSMT.</summary>
public sealed class InboundMessage
{
    public int Id { get; set; }

    public DateTimeOffset ReceivedAt { get; set; }

    /// <summary>Subject of the sender's verified certificate.</summary>
    public string SenderSubject { get; set; } = "";

    public string RemoteAddress { get; set; } = "";

    public TransportMode Mode { get; set; }

    /// <summary>Payload decoded as UTF-8 (invalid sequences replaced).</summary>
    public string Body { get; set; } = "";

    /// <summary>Lowercase hex SHA-256 of the raw payload bytes.</summary>
    public string BodySha256 { get; set; } = "";
}
