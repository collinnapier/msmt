namespace Msmt.Core.Internal;

/// <summary>
/// A non-blocking <see cref="TlsClientProtocol"/> that exposes the ability to trigger a TLS 1.3 key update
/// on demand, which the base BouncyCastle API only ever performs automatically and does not expose
/// publicly, so that Message mode with rekeying (see <see cref="MsmtMessagePeerOptions.RekeyLimit"/>) can request
/// one between messages.
/// </summary>
internal sealed class RekeyableTlsClientProtocol : TlsClientProtocol
{
    /// <summary>Sends a TLS 1.3 key update, also requesting the peer update its own sending keys.</summary>
    public void Rekey() => Send13KeyUpdate(true);
}
