using Banking.Application.Feature2_ExternalTransfers;

namespace Banking.Api.Workers;

public sealed class StatusInquiryHostedService(
    IServiceScopeFactory scopeFactory,
    ILogger<StatusInquiryHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("StatusInquiryHostedService started.");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<ExternalTransferService>();
                await service.RunStatusInquiriesAsync(batchSize: 20, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error in StatusInquiryHostedService loop");
            }

            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }
    }
}
