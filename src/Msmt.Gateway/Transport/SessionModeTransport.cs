using System.Collections.Concurrent;
using Msmt.Core;
using Msmt.Gateway.Configuration;

namespace Msmt.Gateway.Transport;

/// <summary>
/// MSMT session mode. Sends go over one outgoing session per peer, opened on demand and reopened once it ends
/// (sessions end at their negotiated lifetime). Messages arrive on any session, incoming or outgoing.
/// </summary>
public sealed class SessionModeTransport : IMsmtTransport
{
    /// <summary>A session this close to its expiry is replaced instead of used, so a send does not race the close.</summary>
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromSeconds(1);

    private readonly GatewayOptions options;
    private readonly ILogger logger;
    private readonly IMsmtSessionPeer peer;
    private readonly List<IDisposable> subscriptions = [];
    private readonly ConcurrentDictionary<string, IMsmtConnection> outgoing = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> connectLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource stopping = new();

    public SessionModeTransport(GatewayOptions options, MsmtCredentials credentials, ILogger logger)
    {
        this.options = options;
        this.logger = logger;
        peer = new IMsmtSessionPeer.Factory().Create(new MsmtSessionPeerOptions
        {
            Credentials = credentials,
            RequireFullyQualifiedHostname = options.RequireFullyQualifiedHostname,
            HandshakeTimeout = options.Timeouts.Handshake,
            StallTimeout = options.Timeouts.Stall,
            ResponseTimeout = options.Timeouts.Response,
            SessionLifetime = options.Session.Lifetime,
            MaximumSessionLifetime = options.Session.MaximumLifetime,
        });
        subscriptions.Add(peer.Exceptions.Subscribe(ex => logger.LogWarning(ex, "MSMT session peer reported an error")));
        subscriptions.Add(peer.Disconnected.Subscribe(d => logger.LogDebug(d.Exception, "MSMT session with {Remote} ended", $"{d.Connection.Remote.Host}:{d.Connection.Remote.Port}")));
    }

    public int? ListeningPort => peer.Listener?.Port;

    public void Start(InboundHandler handler)
    {
        peer.Receiver = (connection, payload, responder) =>
        {
            byte[] bytes;
            using (payload)
            {
                bytes = payload.Memory.ToArray();
            }

            InboundEnvelope envelope = new(connection.Identity?.Subject, $"{connection.Remote.Host}:{connection.Remote.Port}", TransportMode.Session, bytes);

            // Unavailable: close the session without answering so the sender fails fast and retries.
            TransportSupport.Dispatch(handler, envelope, responder, onUnavailable: connection.Dispose, logger, stopping.Token);
        };
        peer.StartListener(options.ListenPort);
        logger.LogInformation("MSMT session-mode listener on port {Port}", ListeningPort);
    }

    public async Task<SendResult> SendAsync(string peerName, byte[] payload, MsmtSendOptions sendOptions, CancellationToken cancellationToken)
    {
        PeerOptions peerOptions = TransportSupport.Peer(options, peerName);
        (IMsmtConnection? connection, string? error) = await GetConnectionAsync(peerName, peerOptions, cancellationToken);
        if (connection is null)
        {
            return new SendResult(SendOutcome.Failed, Error: error);
        }

        return await TransportSupport.AwaitResponse(() => connection.Request(payload, sendOptions, cancellationToken), cancellationToken);
    }

    public Task<IReadOnlyDictionary<string, string>> GetPeerHealthAsync(CancellationToken cancellationToken)
    {
        Dictionary<string, string> health = new(StringComparer.OrdinalIgnoreCase);
        foreach (string name in options.Peers.Keys)
        {
            health[name] = outgoing.TryGetValue(name, out IMsmtConnection? c) && c.Status == MsmtConnectionStatus.Connected ? "connected" : "disconnected";
        }

        return Task.FromResult<IReadOnlyDictionary<string, string>>(health);
    }

    private async Task<(IMsmtConnection? Connection, string? Error)> GetConnectionAsync(string peerName, PeerOptions peerOptions, CancellationToken cancellationToken)
    {
        SemaphoreSlim gate = connectLocks.GetOrAdd(peerName, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (outgoing.TryGetValue(peerName, out IMsmtConnection? existing))
            {
                if (existing.Status == MsmtConnectionStatus.Connected && !NearExpiry(existing))
                {
                    return (existing, null);
                }

                outgoing.TryRemove(peerName, out _);
                await existing.DisposeAsync();
            }

            IMsmtConnection connection = peer.Connect(TransportSupport.Target(peerOptions));
            bool connected;
            try
            {
                connected = await connection.Wait(cancellationToken);
            }
            catch
            {
                connection.Dispose();
                throw;
            }

            if (!connected)
            {
                connection.Dispose();
                logger.LogWarning("Could not open MSMT session to {Peer} at {Host}:{Port}", peerName, peerOptions.Host, peerOptions.Port);
                return (null, $"Could not open an MSMT session to {peerName}.");
            }

            // TLS has verified the chain and the server name; also pin the peer's certificate subject so another
            // certificate from the same CA cannot stand in for this peer.
            string? subject = connection.Identity?.Subject;
            if (!string.Equals(subject, peerOptions.ExpectedSubject, StringComparison.OrdinalIgnoreCase))
            {
                connection.Dispose();
                logger.LogError("MSMT peer {Peer} presented identity {Subject}, expected {Expected}; not sending", peerName, subject ?? "(none)", peerOptions.ExpectedSubject);
                return (null, $"Peer {peerName} presented identity {subject ?? "(none)"}, expected {peerOptions.ExpectedSubject}.");
            }

            outgoing[peerName] = connection;
            logger.LogInformation("Opened MSMT session to {Peer}, expires {Expiration:o}", peerName, connection.Expiration);
            return (connection, null);
        }
        finally
        {
            gate.Release();
        }
    }

    private static bool NearExpiry(IMsmtConnection connection) =>
        connection.Expiration is DateTime expiration && expiration.ToUniversalTime() - DateTime.UtcNow < ExpiryMargin;

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync();
        foreach (IMsmtConnection connection in outgoing.Values)
        {
            connection.Dispose();
        }

        foreach (IDisposable subscription in subscriptions)
        {
            subscription.Dispose();
        }

        await peer.DisposeAsync();
        stopping.Dispose();
    }
}
