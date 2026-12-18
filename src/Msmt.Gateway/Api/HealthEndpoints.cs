using Microsoft.Extensions.Options;
using Msmt.Core;
using Msmt.Gateway.Configuration;
using Msmt.Gateway.Transport;

namespace Msmt.Gateway.Api;

public static class HealthEndpoints
{
    public static void MapHealthEndpoints(this WebApplication app)
    {
        // Cheap: configuration only, never contacts peers.
        app.MapGet("/node", (IOptions<GatewayOptions> options) =>
        {
            GatewayOptions settings = options.Value;
            return new
            {
                node = settings.NodeName,
                mode = settings.Mode,
                rekeyLimit = settings.RekeyLimit,
                peers = settings.Peers.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
                precedences = Enum.GetNames<Precedence>(),
                fips = MsmtFips.IsEnabled,
                openSsl = MsmtFips.OpenSslVersion,
            };
        });

        app.MapGet("/health", async (IMsmtTransport transport, IOptions<GatewayOptions> options, CancellationToken cancellationToken) =>
        {
            GatewayOptions settings = options.Value;
            return new
            {
                node = settings.NodeName,
                mode = settings.Mode,
                rekeyLimit = settings.RekeyLimit,
                listening = transport.ListeningPort,
                fips = MsmtFips.IsEnabled,
                openSsl = MsmtFips.OpenSslVersion,
                peers = await transport.GetPeerHealthAsync(cancellationToken),
            };
        });
    }
}
