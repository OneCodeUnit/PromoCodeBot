using System.Net;
using PromoCodeBot.Catalog;
using PromoCodeBot.Storage;

namespace PromoCodeBot.Scheduling;

internal sealed class ScheduledPromoCodeCheck(
    IEnumerable<IPromoCodeSource> configuredSources,
    PromoCodeStore store,
    DailyCheckSchedule schedule,
    TimeProvider timeProvider,
    ILogger<ScheduledPromoCodeCheck> logger,
    FallbackSource? fallback = null)
{
    // Пять пауз занимают 21 час, оставляя время для шестой попытки до следующего цикла.
    private static ReadOnlySpan<int> AcceptedRetryHours => [1, 2, 4, 6, 8];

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
        var latest = store.GetLatestCheck(pair.Id);
        var check = schedule.Next(pair.Id, latest, now);
        if (check.DueAt > now)
        {
            return check.DueAt;
        }

        PromoCodeSnapshot? snapshot = null;
        string? failure = null;
        DateTimeOffset? retryAfter = null;
        var accepted = false;
        var wafChallenge = false;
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
            accepted = exception is HttpRequestException { StatusCode: HttpStatusCode.Accepted };
            wafChallenge = exception is SourceHttpException { IsWafChallenge: true };
            retryAfter = (exception as SourceHttpException)?.RetryAfter(timeProvider.GetUtcNow());
        }

        stoppingToken.ThrowIfCancellationRequested();
        var primaryFinishedAt = timeProvider.GetUtcNow();
        var current = schedule.CoalesceAtCompletion(pair.Id, check, primaryFinishedAt);
        var waitsPastCycle = retryAfter is { } primaryDue && primaryDue > primaryFinishedAt &&
            schedule.CoalesceAtCompletion(pair.Id, current, primaryDue).Date > current.Date;
        DateTimeOffset? fallbackRetryAfter = null;
        if (snapshot is null && fallback is not null && (wafChallenge || check.Attempt >= 3 || waitsPastCycle) &&
            (latest?.FallbackRetryAfter is not { } backupDue || backupDue <= primaryFinishedAt) &&
            FallbackSource.For(pair) is { } backup)
        {
            logger.LogWarning("Check for {PairId}, attempt {Attempt} failed: {Reason} Trying fallback {SourceUrl}.",
                pair.Id, check.Attempt, failure, backup.SourceUrl);
            try
            {
                var result = await fallback.ReadSnapshotAsync(backup, stoppingToken);
                var receivedAt = timeProvider.GetUtcNow();
                if (!result.Codes.Any(code => code.IsActiveAt(receivedAt)))
                {
                    throw new InvalidDataException("Fallback returned only expired codes.");
                }
                stoppingToken.ThrowIfCancellationRequested();
                var completed = schedule.CoalesceAtCompletion(pair.Id, check, receivedAt);
                store.ApplySnapshot(pair.Id, completed.Date, completed.Attempt, result, isFallback: true, retryAfter: retryAfter);
                logger.LogInformation("Received and parsed fallback promo codes for {PairId} from {SourceUrl}: {CodeCount} codes.",
                    pair.Id, backup.SourceUrl, result.Codes.Count);
                return schedule.Next(pair.Id, store.GetLatestCheck(pair.Id), timeProvider.GetUtcNow()).DueAt;
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                failure += $" {backup.SourceName} request timed out.";
            }
            catch (Exception exception) when (exception is HttpRequestException or InvalidDataException)
            {
                failure += $" {backup.SourceName}: {exception.Message}";
                fallbackRetryAfter = (exception as SourceHttpException)?.RetryAfter(timeProvider.GetUtcNow());
            }
            stoppingToken.ThrowIfCancellationRequested();
        }

        var finishedAt = timeProvider.GetUtcNow();
        check = schedule.CoalesceAtCompletion(pair.Id, check, finishedAt);
        if (snapshot is not null)
        {
            logger.LogInformation("Received and parsed promo codes for {PairId}, cycle {CycleDate}, attempt {Attempt}: {CodeCount} codes.",
                pair.Id, check.Date, check.Attempt, snapshot.Codes.Count);
            store.ApplySnapshot(pair.Id, check.Date, check.Attempt, snapshot, retryAfter: retryAfter);
        }
        else
        {
            DateTimeOffset? retryAt = null;
            if (check.Attempt < DailyCheckSchedule.MaxAttempts)
            {
                var hours = accepted ? AcceptedRetryHours[check.Attempt - 1] : 1;
                retryAt = finishedAt.AddHours(hours);
                if (retryAfter > retryAt)
                {
                    retryAt = retryAfter;
                }
            }
            logger.LogWarning("Promo code check for {PairId}, cycle {CycleDate}, attempt {Attempt} failed: {Reason}",
                pair.Id, check.Date, check.Attempt, failure);
            store.RecordCheckFailure(pair.Id, check.Date, check.Attempt, retryAt, failure!, retryAfter, fallbackRetryAfter);
        }

        return schedule.Next(pair.Id, store.GetLatestCheck(pair.Id), timeProvider.GetUtcNow()).DueAt;
    }
}
