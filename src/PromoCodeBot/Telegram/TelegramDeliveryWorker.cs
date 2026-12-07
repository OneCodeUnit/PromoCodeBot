using PromoCodeBot.Catalog;
using PromoCodeBot.Scheduling;
using PromoCodeBot.Storage;
using Telegram.Bot.Exceptions;

namespace PromoCodeBot.Telegram;

internal sealed class TelegramDeliveryWorker(
    PromoCodeStore store,
    HourlyNotificationQueue hourly,
    TelegramMessages messages,
    IEnumerable<PromoCodePair> configuredPairs,
    TimeProvider timeProvider,
    ILogger<TelegramDeliveryWorker> logger) : BackgroundService
{
    private static readonly TimeSpan GlobalInterval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan ChatInterval = TimeSpan.FromSeconds(1);
    private readonly Dictionary<string, PromoCodePair> pairs = configuredPairs.ToDictionary(pair => pair.Id, StringComparer.Ordinal);
    private DateTimeOffset nextGlobalSend = DateTimeOffset.MinValue;
    private DateTimeOffset? nextImmediateScan = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var hourlyTask = hourly.RunAsync(PlanHourlyGroupAsync, lifetime.Token);
        var senderTask = RunSenderAsync(lifetime.Token);
        await Task.WhenAny(hourlyTask, senderTask);
        await lifetime.CancelAsync();
        await Task.WhenAll(hourlyTask, senderTask);
    }

    internal Task PlanHourlyGroupAsync(HourlyDeliveryGroup group, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Plan(group.Deliveries);
        store.SignalDeliveryChange();
        return Task.CompletedTask;
    }

    private async Task RunSenderAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var wakeAt = await RunOneAsync(token);
            if (await store.WaitForDeliveryChangeAsync(wakeAt, token))
            {
                nextImmediateScan = DateTimeOffset.MinValue;
            }
        }
    }

    internal async Task<DateTimeOffset?> RunOneAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var now = timeProvider.GetUtcNow();
        if (store.TakeDeliveryChange() || nextImmediateScan <= now)
        {
            foreach (var job in store.GetDueImmediateDeliveries(32))
            {
                Plan([job]);
            }

            nextImmediateScan = store.GetNextUnplannedImmediateDelivery();
        }

        var candidate = store.GetNextDeliveryPlan();
        if (candidate is null)
        {
            return nextImmediateScan;
        }

        var due = candidate.DueAt > nextGlobalSend ? candidate.DueAt : nextGlobalSend;
        now = timeProvider.GetUtcNow();
        if (due > now)
        {
            return nextImmediateScan is { } scan && scan < due ? scan : due;
        }

        if (store.GetDeliveryPart(candidate.Id) is not { } part)
        {
            return now;
        }

        if (!pairs.TryGetValue(part.Subscription.PairId, out var pair))
        {
            store.CancelDeliveryPlan(part, now);
            return now;
        }

        if (part.Html is null)
        {
            store.CompleteDeliveryPart(part, nextChatSend: null);
            return now;
        }

        try
        {
            await messages.SendTextAsync(part.Subscription.ChatId, TelegramCards.FilterSavedLinks(pair, part.Html), token);
            var sentAt = RecordAttempt();
            store.CompleteDeliveryPart(part, sentAt + ChatInterval);
        }
        catch (ApiRequestException exception) when (exception.ErrorCode == 403)
        {
            RecordAttempt();
            store.BlockDeliveries(part.Subscription.ChatId);
            logger.LogInformation("Telegram refused deliveries for a chat. Pending notifications were cancelled.");
        }
        catch (ApiRequestException exception) when (exception.ErrorCode is 429 or 401)
        {
            var attemptedAt = RecordAttempt();
            var seconds = exception.ErrorCode == 429 ? Math.Max(1, exception.Parameters?.RetryAfter ?? 30) : 60;
            var retryAt = attemptedAt.AddSeconds(seconds);
            store.RetryDeliveryPart(part, retryAt, attemptedAt + ChatInterval, global: true);
            logger.LogWarning("Telegram delivery was deferred with API status {Status}.", exception.ErrorCode);
        }
        catch (ApiRequestException exception) when (exception.ErrorCode is >= 400 and < 500)
        {
            var attemptedAt = RecordAttempt();
            store.CancelDeliveryPlan(part, attemptedAt + ChatInterval);
            logger.LogWarning("Telegram delivery was cancelled with API status {Status}.", exception.ErrorCode);
        }
        catch (Exception exception) when (!token.IsCancellationRequested &&
            exception is ApiRequestException or RequestException or HttpRequestException or OperationCanceledException)
        {
            var attemptedAt = RecordAttempt();
            var seconds = Math.Min(300, 5 * (1 << Math.Min(part.Failures, 6)));
            store.RetryDeliveryPart(part, attemptedAt.AddSeconds(seconds), attemptedAt + ChatInterval);
            logger.LogWarning("Telegram delivery will be retried after {ErrorType}.", exception.GetType().Name);
        }

        return timeProvider.GetUtcNow();
    }

    private void Plan(IReadOnlyList<PendingDelivery> jobs)
    {
        if (jobs.Count == 0)
        {
            return;
        }

        if (pairs.TryGetValue(jobs[0].Subscription.PairId, out var pair))
        {
            store.PlanDelivery(jobs, (kind, items) => TelegramCards.Plan(pair, kind, items));
        }
        else
        {
            store.CancelUnplannedDeliveries(jobs);
        }
    }

    private DateTimeOffset RecordAttempt()
    {
        var now = timeProvider.GetUtcNow();
        nextGlobalSend = now + GlobalInterval;
        return now;
    }
}
