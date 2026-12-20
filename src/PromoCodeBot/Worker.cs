using PromoCodeBot.Catalog;
using PromoCodeBot.Scheduling;

namespace PromoCodeBot;

internal sealed class Worker(ScheduledPromoCodeCheck check, IEnumerable<PromoCodePair> configuredPairs, TimeProvider timeProvider)
    : BackgroundService
{
    private readonly PromoCodePair[] pairs = configuredPairs.ToArray();
    private static readonly TimeSpan MaxTimerDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    /// <summary>Проверяет все пары по их расписанию и ждёт ближайшего срока среди них.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var runAt = await RunDueChecksAsync(stoppingToken);
            var delay = runAt - timeProvider.GetUtcNow();
            if (delay > TimeSpan.Zero)
            {
                // Retry-After может превышать максимальный интервал системного таймера.
                await Task.Delay(delay > MaxTimerDelay ? MaxTimerDelay : delay, timeProvider, stoppingToken);
            }
        }
    }

    internal async Task<DateTimeOffset> RunDueChecksAsync(CancellationToken stoppingToken)
    {
        var deadlines = new DateTimeOffset[pairs.Length];
        for (var index = 0; index < pairs.Length; index++)
        {
            deadlines[index] = await check.RunIfDueAsync(pairs[index], stoppingToken);
        }

        return deadlines.Min();
    }
}
