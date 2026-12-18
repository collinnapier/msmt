using Msmt.Core;

namespace Msmt.Gateway.Configuration;

/// <summary>MSMT transport mode used by the whole system (listener and sender).</summary>
public enum TransportMode
{
    /// <summary>Message mode; with <see cref="GatewayOptions.RekeyLimit"/> &gt; 1, message mode with rekeying.</summary>
    Message,

    /// <summary>Session mode.</summary>
    Session,
}

/// <summary>Gateway configuration, bound from the <c>Gateway</c> configuration section.</summary>
public sealed class GatewayOptions
{
    public const string SectionName = "Gateway";

    public string NodeName { get; set; } = "";

    public TransportMode Mode { get; set; } = TransportMode.Message;

    /// <summary>Message mode only. 1 = a fresh TLS connection per message; above 1 = rekeying. Must match on both nodes.</summary>
    public int RekeyLimit { get; set; } = 1;

    /// <summary>MSMT listener port; 0 picks a free port.</summary>
    public int ListenPort { get; set; }

    /// <summary>Leave true outside local demos: ICD §5.3.4 requires fully qualified DNS hostnames in SNI.</summary>
    public bool RequireFullyQualifiedHostname { get; set; } = true;

    /// <summary>Refuse to start unless MSMT TLS runs under the OpenSSL FIPS provider. The container image sets this.</summary>
    public bool RequireFips { get; set; }

    public CertificateOptions Certificate { get; set; } = new();

    /// <summary>SQLite connection string.</summary>
    public string Database { get; set; } = "";

    /// <summary>Remote MSMT nodes, keyed by name; the key is the <c>Destination</c> of outbound messages.</summary>
    public Dictionary<string, PeerOptions> Peers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public OutboxOptions Outbox { get; set; } = new();

    public TimeoutOptions Timeouts { get; set; } = new();

    public SessionOptions Session { get; set; } = new();

    /// <summary>Identical bodies from the same sender within this window are treated as duplicates.</summary>
    public TimeSpan DuplicateWindow { get; set; } = TimeSpan.FromHours(24);

    public Dictionary<Precedence, PrecedenceMapping> PrecedenceMap { get; set; } = new()
    {
        [Precedence.FlashOverride] = new() { Priority = 4, Dscp = 46 },
        [Precedence.Flash] = new() { Priority = 3, Dscp = 46 },
        [Precedence.Immediate] = new() { Priority = 2, Dscp = 34 },
        [Precedence.Priority] = new() { Priority = 1, Dscp = 26 },
        [Precedence.Routine] = new() { Priority = 0, Dscp = 0 },
    };

    /// <summary>Builds the MSMT send options for a message of the given precedence.</summary>
    public MsmtSendOptions SendOptionsFor(Precedence precedence)
    {
        PrecedenceMapping mapping = PrecedenceMap.TryGetValue(precedence, out PrecedenceMapping? found) ? found : new PrecedenceMapping();
        return new MsmtSendOptions { Priority = mapping.Priority, Dscp = mapping.Dscp };
    }

    /// <summary>Returns a description of every configuration error; empty when valid.</summary>
    public IEnumerable<string> Validate()
    {
        if (string.IsNullOrWhiteSpace(NodeName))
        {
            yield return "Gateway:NodeName is required.";
        }

        if (RekeyLimit < 1)
        {
            yield return "Gateway:RekeyLimit must be at least 1.";
        }

        if (ListenPort is < 0 or > 65535)
        {
            yield return "Gateway:ListenPort must be between 0 and 65535.";
        }

        if (string.IsNullOrWhiteSpace(Certificate.CertPem) || string.IsNullOrWhiteSpace(Certificate.KeyPem))
        {
            yield return "Gateway:Certificate:CertPem and KeyPem are required.";
        }

        if (string.IsNullOrWhiteSpace(Database))
        {
            yield return "Gateway:Database is required.";
        }

        foreach ((string name, PeerOptions peer) in Peers)
        {
            if (string.IsNullOrWhiteSpace(peer.Host))
            {
                yield return $"Gateway:Peers:{name}:Host is required.";
            }

            if (peer.Port is < 1 or > 65535)
            {
                yield return $"Gateway:Peers:{name}:Port must be between 1 and 65535.";
            }

            if (string.IsNullOrWhiteSpace(peer.ServerName))
            {
                yield return $"Gateway:Peers:{name}:ServerName is required.";
            }

            if (string.IsNullOrWhiteSpace(peer.ExpectedSubject))
            {
                yield return $"Gateway:Peers:{name}:ExpectedSubject is required.";
            }
        }

        if (Outbox.MaxAttempts < 1)
        {
            yield return "Gateway:Outbox:MaxAttempts must be at least 1.";
        }

        if (Outbox.MaxConcurrentSends < 1)
        {
            yield return "Gateway:Outbox:MaxConcurrentSends must be at least 1.";
        }

        foreach ((Precedence precedence, PrecedenceMapping mapping) in PrecedenceMap)
        {
            if (mapping.Dscp is < 0 or > 63)
            {
                yield return $"Gateway:PrecedenceMap:{precedence}:Dscp must be between 0 and 63.";
            }
        }
    }
}

public sealed class CertificateOptions
{
    /// <summary>PEM file holding this node's certificate.</summary>
    public string CertPem { get; set; } = "";

    /// <summary>PEM file holding this node's private key.</summary>
    public string KeyPem { get; set; } = "";

    /// <summary>PEM file holding the trusted authorities; optional.</summary>
    public string? CaPem { get; set; }

    /// <summary>CRL files peer certificates are checked against; none = no revocation checking.</summary>
    public string[] CrlPem { get; set; } = [];
}

public sealed class PeerOptions
{
    public string Host { get; set; } = "";

    public int Port { get; set; }

    /// <summary>TLS server name (SNI) presented to, and validated against, the peer's certificate.</summary>
    public string ServerName { get; set; } = "";

    /// <summary>Certificate subject the peer must present to deliver inbound messages, e.g. <c>CN=node-b</c>.</summary>
    public string ExpectedSubject { get; set; } = "";
}

public sealed class OutboxOptions
{
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

    public int MaxAttempts { get; set; } = 10;

    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(5);

    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromMinutes(5);

    public int MaxConcurrentSends { get; set; } = 4;
}

public sealed class TimeoutOptions
{
    public TimeSpan Handshake { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan Stall { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan Response { get; set; } = TimeSpan.FromMinutes(2);
}

public sealed class SessionOptions
{
    /// <summary>Lifetime this node requests for sessions it opens.</summary>
    public TimeSpan Lifetime { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Longest lifetime this node accepts for sessions opened to it.</summary>
    public TimeSpan MaximumLifetime { get; set; } = TimeSpan.FromMinutes(10);
}
