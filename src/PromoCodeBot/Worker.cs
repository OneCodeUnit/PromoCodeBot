using PromoCodeBot.Catalog;

namespace PromoCodeBot;

internal sealed class Worker(
    PromoCodePair pair,
    TimeProvider timeProvider,
    ILogger<Worker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("PromoCodeBot started for {PairId} at {StartedAtUtc}.", pair.Id, timeProvider.GetUtcNow());
        return Task.CompletedTask;
    }
}
