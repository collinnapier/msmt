using Msmt.Core;
using Msmt.Gateway.Configuration;

namespace Msmt.Gateway.Transport;

/// <summary>
/// MSMT message mode (a fresh TLS connection per message) or, with <see cref="GatewayOptions.RekeyLimit"/> &gt; 1,
/// message mode with rekeying. One <see cref="IMsmtMessagePeer"/> both sends and listens.
/// </summary>
public sealed class MessageModeTransport : IMsmtTransport
{
    private readonly GatewayOptions options;
    private readonly MsmtCredentials credentials;
    private readonly ILogger logger;
    private readonly IMsmtMessagePeer peer;
    private readonly IDisposable exceptionSubscription;
    private readonly CancellationTokenSource stopping = new();

    public MessageModeTransport(GatewayOptions options, MsmtCredentials credentials, ILogger logger)
    {
        this.options = options;
        this.credentials = credentials;
        this.logger = logger;
        peer = new IMsmtMessagePeer.Factory().Create(new MsmtMessagePeerOptions
        {
            Credentials = credentials,
            RekeyLimit = options.RekeyLimit,
            RequireFullyQualifiedHostname = options.RequireFullyQualifiedHostname,
            HandshakeTimeout = options.Timeouts.Handshake,
            StallTimeout = options.Timeouts.Stall,
            ResponseTimeout = options.Timeouts.Response,
        });
        exceptionSubscription = peer.Exceptions.Subscribe(ex => logger.LogWarning(ex, "MSMT message peer reported an error"));
    }

    public int? ListeningPort => peer.Listener?.Port;

    public void Start(InboundHandler handler)
    {
        peer.Receiver = (source, identity, payload, responder) =>
        {
            byte[] bytes;
            using (payload)
            {
                bytes = payload.Memory.ToArray();
            }

            InboundEnvelope envelope = new(identity.Subject, $"{source.Host}:{source.Port}", TransportMode.Message, bytes);

            // Unavailable: the message peer exposes no connection to close, so leave the message unanswered and let
            // the sender's ResponseTimeout turn it into a retryable failure.
            TransportSupport.Dispatch(handler, envelope, responder, onUnavailable: null, logger, stopping.Token);
        };
        peer.StartListener(options.ListenPort);
        logger.LogInformation("MSMT message-mode listener on port {Port} (rekey limit {RekeyLimit})", ListeningPort, options.RekeyLimit);
    }

    public Task<SendResult> SendAsync(string peerName, byte[] payload, MsmtSendOptions sendOptions, CancellationToken cancellationToken)
    {
        MsmtNameTarget target = TransportSupport.Target(TransportSupport.Peer(options, peerName));
        return TransportSupport.AwaitResponse(() => peer.Request(target, payload, sendOptions, cancellationToken), cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, string>> GetPeerHealthAsync(CancellationToken cancellationToken)
    {
        MsmtReachabilityChecker checker = new();
        MsmtOptions reachOptions = new()
        {
            Credentials = credentials,
            HandshakeTimeout = options.Timeouts.Handshake,
            StallTimeout = options.Timeouts.Stall,
            ResponseTimeout = options.Timeouts.Handshake,
        };

        Dictionary<string, string> health = new(StringComparer.OrdinalIgnoreCase);
        foreach ((string name, PeerOptions peerOptions) in options.Peers)
        {
            bool reachable;
            try
            {
                reachable = await checker.Reach(TransportSupport.Target(peerOptions), reachOptions, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogDebug(ex, "Reachability check of {Peer} failed", name);
                reachable = false;
            }

            health[name] = reachable ? "reachable" : "unreachable";
        }

        return health;
    }

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync();
        exceptionSubscription.Dispose();
        await peer.DisposeAsync();
        stopping.Dispose();
    }
}
