using Banking.Application.Feature2_ExternalTransfers;

namespace Banking.Api.Workers;

public sealed class OutboxRelayHostedService(
    IServiceScopeFactory scopeFactory,
    ILogger<OutboxRelayHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("OutboxRelayHostedService started.");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<ExternalTransferService>();
                int processed = await service.ProcessOutboxBatchAsync(batchSize: 25, stoppingToken);
                if (processed == 0)
                    await Task.Delay(TimeSpan.FromMilliseconds(250), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error in OutboxRelayHostedService loop");
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
        }
    }
}
