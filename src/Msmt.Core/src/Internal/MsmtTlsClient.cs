namespace Msmt.Core.Internal;

/// <summary>The connecting side's TLS settings for one connection, and the server identity it verified.</summary>
/// <param name="credentials">This side's identity and the certificate authorities it trusts.</param>
/// <param name="target">The remote peer; its server name is sent as SNI and checked against its certificate.</param>
internal sealed class MsmtTlsClient(MsmtCredentials credentials, MsmtNameTarget target)
{
    public MsmtCredentials Credentials => credentials;

    public MsmtNameTarget Target => target;

    /// <summary>Gets the server's verified identity once the handshake has completed.</summary>
    public MsmtIdentity? ServerIdentity { get; internal set; }
}
