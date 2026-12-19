using PromoCodeBot.Storage;

namespace PromoCodeBot.Scheduling;

public sealed class HourlyNotificationQueue(PromoCodeStore store, TimeProvider timeProvider, TimeZoneInfo timeZone)
{
    /// <summary>Ожидает наступления часовых рассылок и запускает обработку готовых групп уведомлений.</summary>
    public async Task RunAsync(
        Func<HourlyDeliveryGroup, CancellationToken, Task> deliver, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var through = timeProvider.GetUtcNow();
            var nextHour = DailyTime.NextHour(through, timeZone);
            foreach (var group in store.EnumerateHourlyDeliveries(through))
            {
                stoppingToken.ThrowIfCancellationRequested();
                await deliver(group, stoppingToken);
            }

            var remaining = nextHour - timeProvider.GetUtcNow();
            while (remaining > TimeSpan.Zero)
            {
                await Task.Delay(remaining, timeProvider, stoppingToken);
                remaining = nextHour - timeProvider.GetUtcNow();
            }
        }
    }
}
