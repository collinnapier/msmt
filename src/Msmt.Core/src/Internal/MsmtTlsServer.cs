namespace Msmt.Core.Internal;

/// <summary>The accepting side's TLS settings for one connection, and the client identity it verified.</summary>
/// <param name="credentials">This side's identity and the certificate authorities it trusts.</param>
/// <param name="requireFullyQualifiedHostname">Whether the client's server_name must be a DNS host name; otherwise an IP literal is also accepted.</param>
internal sealed class MsmtTlsServer(MsmtCredentials credentials, bool requireFullyQualifiedHostname)
{
    public MsmtCredentials Credentials => credentials;

    public bool RequireFullyQualifiedHostname => requireFullyQualifiedHostname;

    /// <summary>Gets the client's verified identity once the handshake has completed.</summary>
    public MsmtIdentity? ClientIdentity { get; internal set; }
}
