using Msmt.Core;
using Msmt.Gateway.Configuration;

namespace Msmt.Gateway.Transport;

public static class MsmtTransportFactory
{
    /// <summary>Loads this node's MSMT credentials and CRLs from the files in <see cref="GatewayOptions.Certificate"/> (paths already resolved).</summary>
    public static MsmtCredentials LoadCredentials(GatewayOptions options) =>
        MsmtCredentials.FromPemFiles(options.Certificate.CertPem, options.Certificate.KeyPem, options.Certificate.CaPem)
            .WithCrlFiles(options.Certificate.CrlPem);

    /// <summary>Creates the transport for <see cref="GatewayOptions.Mode"/>.</summary>
    public static IMsmtTransport Create(GatewayOptions options, ILoggerFactory loggerFactory)
    {
        MsmtCredentials credentials = LoadCredentials(options);
        return options.Mode switch
        {
            TransportMode.Message => new MessageModeTransport(options, credentials, loggerFactory.CreateLogger<MessageModeTransport>()),
            TransportMode.Session => new SessionModeTransport(options, credentials, loggerFactory.CreateLogger<SessionModeTransport>()),
            _ => throw new NotSupportedException($"Transport mode {options.Mode} is not supported."),
        };
    }
}
