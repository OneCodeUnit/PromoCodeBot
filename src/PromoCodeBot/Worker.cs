using PromoCodeBot.Game8;

namespace PromoCodeBot;

internal sealed class Worker(ScheduledGame8Check check, TimeProvider timeProvider) : BackgroundService
{
    /// <summary>Повторяет плановую проверку и ждёт рассчитанный интервал до следующего запуска.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var runAt = await check.RunIfDueAsync(stoppingToken);
            var delay = runAt - timeProvider.GetUtcNow();
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, timeProvider, stoppingToken);
            }
        }
    }
}
