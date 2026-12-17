using Microsoft.Extensions.Options;
using Msmt.Gateway.Configuration;
using Msmt.Gateway.Transport;

namespace Msmt.Gateway.Api;

public static class HealthEndpoints
{
    public static void MapHealthEndpoints(this WebApplication app)
    {
        app.MapGet("/health", async (IMsmtTransport transport, IOptions<GatewayOptions> options, CancellationToken cancellationToken) =>
        {
            GatewayOptions settings = options.Value;
            return new
            {
                node = settings.NodeName,
                mode = settings.Mode,
                rekeyLimit = settings.RekeyLimit,
                listening = transport.ListeningPort,
                peers = await transport.GetPeerHealthAsync(cancellationToken),
            };
        });
    }
}
