using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Msmt.Core;
using Msmt.Gateway.Api;
using Msmt.Gateway.Configuration;
using Msmt.Gateway.Data;
using Msmt.Gateway.Inbound;
using Msmt.Gateway.Outbox;
using Msmt.Gateway.Transport;

namespace Msmt.Gateway;

/// <summary>Builds the gateway: MSMT transport, inbound store, outbox sender and HTTP API.</summary>
public static class GatewayApp
{
    public static WebApplication Create(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
        configure?.Invoke(builder);

        GatewayOptions options = builder.Configuration.GetSection(GatewayOptions.SectionName).Get<GatewayOptions>() ?? new GatewayOptions();
        List<string> errors = options.Validate().ToList();
        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Invalid gateway configuration:" + Environment.NewLine + string.Join(Environment.NewLine, errors));
        }

        if (options.RequireFips && !MsmtFips.IsEnabled)
        {
            throw new InvalidOperationException(
                "Gateway:RequireFips is true but the OpenSSL FIPS provider is not active. Run the container image, or set " +
                "OPENSSL_CONF to a configuration that activates the FIPS provider with default_properties = fips=yes.");
        }

        string root = builder.Environment.ContentRootPath;
        options.Certificate.CertPem = Path.GetFullPath(options.Certificate.CertPem, root);
        options.Certificate.KeyPem = Path.GetFullPath(options.Certificate.KeyPem, root);
        if (!string.IsNullOrWhiteSpace(options.Certificate.CaPem))
        {
            options.Certificate.CaPem = Path.GetFullPath(options.Certificate.CaPem, root);
        }

        options.Certificate.CrlPem = [.. options.Certificate.CrlPem.Select(path => Path.GetFullPath(path, root))];

        builder.Services.AddSingleton(Options.Create(options));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddDbContextFactory<GatewayDbContext>(db => db.UseSqlite(options.Database));
        builder.Services.AddSingleton<IMsmtTransport>(sp => MsmtTransportFactory.Create(options, sp.GetRequiredService<ILoggerFactory>()));
        builder.Services.AddSingleton<InboundStore>();
        builder.Services.AddSingleton<OutboxProcessor>();
        builder.Services.AddHostedService<GatewayStartup>(); // must start before the outbox sender: creates the database
        builder.Services.AddHostedService<OutboxSender>();
        builder.Services.ConfigureHttpJsonOptions(json => json.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddOpenApi();

        WebApplication app = builder.Build();
        if (app.Environment.IsDevelopment() || app.Environment.EnvironmentName.StartsWith("Node", StringComparison.Ordinal))
        {
            app.MapOpenApi();
        }

        app.MapConsoleEndpoints();
        app.MapMessageEndpoints();
        app.MapHealthEndpoints();
        return app;
    }

    /// <summary>Creates the database, then starts the MSMT listener feeding the inbound store.</summary>
    private sealed class GatewayStartup(
        IDbContextFactory<GatewayDbContext> dbFactory,
        IMsmtTransport transport,
        InboundStore inboundStore,
        IOptions<GatewayOptions> options,
        ILogger<GatewayStartup> logger) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await using (GatewayDbContext db = await dbFactory.CreateDbContextAsync(cancellationToken))
            {
                await db.Database.EnsureCreatedAsync(cancellationToken);
            }

            transport.Start(inboundStore.HandleAsync);
            GatewayOptions settings = options.Value;
            logger.LogInformation("Gateway {Node} ready: mode {Mode}, MSMT port {Port}, peers {Peers}, OpenSSL {OpenSsl}, FIPS {Fips}",
                settings.NodeName, settings.Mode, transport.ListeningPort, string.Join(", ", settings.Peers.Keys), MsmtFips.OpenSslVersion, MsmtFips.IsEnabled);
            if (settings.Certificate.CrlPem.Length == 0)
            {
                logger.LogWarning("No CRLs configured (Gateway:Certificate:CrlPem): peer certificates are not checked for revocation.");
            }
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
