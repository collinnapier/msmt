using Msmt.Core;
using Msmt.Gateway.Configuration;

namespace Msmt.Gateway.Transport;

/// <summary>Outcome of one send.</summary>
public enum SendOutcome
{
    /// <summary>The remote application accepted the message (ACK).</summary>
    Accepted,

    /// <summary>The remote application rejected the message (NACK); final, never retried.</summary>
    Rejected,

    /// <summary>The message was not answered (timeout, connection failure); retryable.</summary>
    Failed,
}

public sealed record SendResult(SendOutcome Outcome, string? ResponseText = null, string? Error = null);

/// <summary>What the gateway decided about a received message.</summary>
public enum InboundDisposition
{
    /// <summary>Stored (or a known duplicate): answer with Accept.</summary>
    Accepted,

    /// <summary>Not acceptable (e.g. unknown sender): answer with Reject.</summary>
    Rejected,

    /// <summary>Temporarily unable to store: give no answer, so the sender sees a retryable failure.</summary>
    Unavailable,
}

/// <summary>A message received over MSMT.</summary>
/// <param name="SenderSubject">Verified certificate subject of the sender; null when unknown.</param>
public sealed record InboundEnvelope(string? SenderSubject, string RemoteAddress, TransportMode Mode, byte[] Payload);

public delegate Task<InboundDisposition> InboundHandler(InboundEnvelope envelope, CancellationToken cancellationToken);

/// <summary>The gateway's view of MSMT: send to a named peer, receive from any configured peer.</summary>
public interface IMsmtTransport : IAsyncDisposable
{
    /// <summary>Port the MSMT listener actually listens on, once started.</summary>
    int? ListeningPort { get; }

    /// <summary>Starts the MSMT listener on <see cref="GatewayOptions.ListenPort"/>, routing received messages to <paramref name="handler"/>.</summary>
    void Start(InboundHandler handler);

    /// <summary>Sends <paramref name="payload"/> to the peer named <paramref name="peerName"/> and waits for its answer.</summary>
    /// <exception cref="ArgumentException"><paramref name="peerName"/> is not configured.</exception>
    Task<SendResult> SendAsync(string peerName, byte[] payload, MsmtSendOptions options, CancellationToken cancellationToken);

    /// <summary>Health per configured peer: reachable/unreachable (message mode) or connected/disconnected (session mode).</summary>
    Task<IReadOnlyDictionary<string, string>> GetPeerHealthAsync(CancellationToken cancellationToken);
}
