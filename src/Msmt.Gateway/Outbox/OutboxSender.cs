using Microsoft.Extensions.Options;
using Msmt.Gateway.Configuration;

namespace Msmt.Gateway.Outbox;

/// <summary>Background loop driving <see cref="OutboxProcessor"/>: fills free send slots, otherwise waits a poll interval.</summary>
public sealed class OutboxSender(OutboxProcessor processor, IOptions<GatewayOptions> options, TimeProvider time, ILogger<OutboxSender> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            int started = 0;
            try
            {
                started = await processor.StartDueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Outbox cycle failed");
            }

            if (started == 0)
            {
                try
                {
                    await Task.Delay(options.Value.Outbox.PollInterval, time, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        await processor.WhenIdleAsync();
    }
}
