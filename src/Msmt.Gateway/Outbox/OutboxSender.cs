using Microsoft.Extensions.Options;
using Msmt.Gateway.Configuration;

namespace Msmt.Gateway.Outbox;

/// <summary>Background loop driving <see cref="OutboxProcessor"/>.</summary>
public sealed class OutboxSender(OutboxProcessor processor, IOptions<GatewayOptions> options, TimeProvider time, ILogger<OutboxSender> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await processor.ResetInFlightAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            int processed = 0;
            try
            {
                processed = await processor.ProcessDueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Outbox cycle failed");
            }

            if (processed == 0)
            {
                try
                {
                    await Task.Delay(options.Value.Outbox.PollInterval, time, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }
}
