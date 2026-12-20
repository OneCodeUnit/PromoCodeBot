using PromoCodeBot.Catalog;
using PromoCodeBot.Storage;

namespace PromoCodeBot.Scheduling;

internal sealed class ScheduledPromoCodeCheck(
    IEnumerable<IPromoCodeSource> configuredSources,
    PromoCodeStore store,
    DailyCheckSchedule schedule,
    TimeProvider timeProvider,
    ILogger<ScheduledPromoCodeCheck> logger)
{
    private readonly Dictionary<string, IPromoCodeSource> sources =
        configuredSources.ToDictionary(source => source.SourceId, StringComparer.Ordinal);

    /// <summary>Выполняет проверку по расписанию, сохраняет результат и возвращает срок следующего запуска.</summary>
    /// <remarks>Сетевые и структурные ошибки записываются как сбой цикла; отмена приложения не считается ошибкой проверки.</remarks>
    public async Task<DateTimeOffset> RunIfDueAsync(PromoCodePair pair, CancellationToken stoppingToken)
    {
        stoppingToken.ThrowIfCancellationRequested();
        if (!sources.TryGetValue(pair.SourceId, out var source))
        {
            throw new InvalidOperationException($"No promo code source '{pair.SourceId}' is registered for pair '{pair.Id}'.");
        }

        var now = timeProvider.GetUtcNow();
        var check = schedule.Next(pair.Id, store.GetLatestCheck(pair.Id), now);
        if (check.DueAt > now)
        {
            return check.DueAt;
        }

        PromoCodeSnapshot? snapshot = null;
        string? failure = null;
        DateTimeOffset? retryAfter = null;
        logger.LogInformation("Requesting promo codes for {PairId} from {SourceUrl}, cycle {CycleDate}, attempt {Attempt}.",
            pair.Id, pair.SourceUrl, check.Date, check.Attempt);
        try
        {
            snapshot = await source.ReadSnapshotAsync(pair, stoppingToken);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            failure = $"{pair.SourceName} request timed out.";
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidDataException)
        {
            failure = exception.Message;
            retryAfter = (exception as SourceHttpException)?.RetryAfter(timeProvider.GetUtcNow());
        }

        stoppingToken.ThrowIfCancellationRequested();
        var finishedAt = timeProvider.GetUtcNow();
        check = schedule.CoalesceAtCompletion(pair.Id, check, finishedAt);
        if (snapshot is not null)
        {
            logger.LogInformation("Received and parsed promo codes for {PairId}, cycle {CycleDate}, attempt {Attempt}: {CodeCount} codes.",
                pair.Id, check.Date, check.Attempt, snapshot.Codes.Count);
            store.ApplySnapshot(pair.Id, check.Date, check.Attempt, snapshot);
        }
        else
        {
            var retryAt = check.Attempt < DailyCheckSchedule.MaxAttempts ? finishedAt.AddHours(1) : (DateTimeOffset?)null;
            logger.LogWarning("Promo code check for {PairId}, cycle {CycleDate}, attempt {Attempt} failed: {Reason}",
                pair.Id, check.Date, check.Attempt, failure);
            if (retryAfter > retryAt)
            {
                retryAt = retryAfter;
            }
            store.RecordCheckFailure(pair.Id, check.Date, check.Attempt, retryAt, failure!, retryAfter);
        }

        return schedule.Next(pair.Id, store.GetLatestCheck(pair.Id), timeProvider.GetUtcNow()).DueAt;
    }
}
