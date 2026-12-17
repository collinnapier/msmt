using System.Text;
using Msmt.Core;
using Msmt.Gateway.Configuration;

namespace Msmt.Gateway.Transport;

/// <summary>Behaviour shared by the message-mode and session-mode transports.</summary>
internal static class TransportSupport
{
    public static PeerOptions Peer(GatewayOptions options, string peerName) =>
        options.Peers.TryGetValue(peerName, out PeerOptions? peer)
            ? peer
            : throw new ArgumentException($"Unknown MSMT peer '{peerName}'.", nameof(peerName));

    public static MsmtNameTarget Target(PeerOptions peer) => new() { Host = peer.Host, Port = peer.Port, ServerName = peer.ServerName };

    /// <summary>Waits for the remote answer and maps it: Accept → Accepted, Reject → Rejected, anything else → Failed (retryable).</summary>
    public static async Task<SendResult> AwaitResponse(Func<Task<MsmtResponse>> request, CancellationToken cancellationToken)
    {
        try
        {
            MsmtResponse response = await request();
            using (response.Payload)
            {
                string? text = response.Payload.Memory.Length > 0 ? Encoding.UTF8.GetString(response.Payload.Memory.Span) : null;
                return new SendResult(response.Success ? SendOutcome.Accepted : SendOutcome.Rejected, text);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new SendResult(SendOutcome.Failed, Error: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Runs <paramref name="handler"/> off the library's receive thread and answers the sender: Accept, Reject, or for
    /// <see cref="InboundDisposition.Unavailable"/> no answer at all (after <paramref name="onUnavailable"/>).
    /// </summary>
    public static void Dispatch(
        InboundHandler handler,
        InboundEnvelope envelope,
        IMsmtResponder? responder,
        Action? onUnavailable,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        _ = Task.Run(async () =>
        {
            InboundDisposition disposition;
            try
            {
                disposition = await handler(envelope, cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Inbound handler failed for message from {Sender}", envelope.SenderSubject);
                disposition = InboundDisposition.Unavailable;
            }

            try
            {
                switch (disposition)
                {
                    case InboundDisposition.Accepted:
                        responder?.Accept();
                        break;
                    case InboundDisposition.Rejected:
                        responder?.Reject();
                        break;
                    default:
                        onUnavailable?.Invoke();
                        break;
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not answer message from {Sender}", envelope.SenderSubject);
            }
        });
    }
}
