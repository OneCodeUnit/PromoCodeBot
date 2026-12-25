using PromoCodeBot.Catalog;
using PromoCodeBot.Scheduling;

namespace PromoCodeBot;

internal sealed class Worker(ScheduledPromoCodeCheck check, IEnumerable<PromoGame> configuredGames, TimeProvider timeProvider)
    : BackgroundService
{
    private readonly PromoGame[] games = configuredGames.ToArray();
    private static readonly TimeSpan MaxTimerDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    /// <summary>Проверяет все игры по их расписанию и ждёт ближайшего срока среди них.</summary>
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
        var deadlines = new DateTimeOffset[games.Length];
        for (var index = 0; index < games.Length; index++)
        {
            deadlines[index] = await check.RunIfDueAsync(games[index], stoppingToken);
        }

        return deadlines.Min();
    }
}
