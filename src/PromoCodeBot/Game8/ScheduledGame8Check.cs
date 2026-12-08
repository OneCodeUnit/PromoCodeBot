using PromoCodeBot.Catalog;
using PromoCodeBot.Scheduling;
using PromoCodeBot.Storage;

namespace PromoCodeBot.Game8;

public sealed class ScheduledGame8Check(
    Game8PageClient client,
    Game8PageParser parser,
    PromoCodeStore store,
    DailyCheckSchedule schedule,
    TimeProvider timeProvider,
    ILogger<ScheduledGame8Check> logger)
{
    /// <summary>Выполняет проверку по расписанию, сохраняет результат и возвращает срок следующего запуска.</summary>
    /// <remarks>Сетевые и структурные ошибки записываются как сбой цикла; отмена приложения не считается ошибкой проверки.</remarks>
    public async Task<DateTimeOffset> RunIfDueAsync(PromoCodePair pair, CancellationToken stoppingToken)
    {
        stoppingToken.ThrowIfCancellationRequested();
        var now = timeProvider.GetUtcNow();
        var check = schedule.Next(pair.Id, store.GetLatestCheck(pair.Id), now);
        if (check.DueAt > now)
        {
            return check.DueAt;
        }

        PromoCodeSnapshot? snapshot = null;
        string? failure = null;
        var stage = "request";
        logger.LogInformation("Requesting promo codes for {PairId} from {SourceUrl}, cycle {CycleDate}, attempt {Attempt}.",
            pair.Id, pair.SourceUrl, check.Date, check.Attempt);
        try
        {
            var html = await client.GetHtmlAsync(pair, stoppingToken);
            stage = "parse";
            snapshot = parser.Parse(html, pair);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            failure = "Game8 request timed out.";
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidDataException)
        {
            failure = exception.Message;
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
            logger.LogWarning("Promo code check for {PairId}, cycle {CycleDate}, attempt {Attempt} failed during {Stage}: {Reason}",
                pair.Id, check.Date, check.Attempt, stage, failure);
            store.RecordCheckFailure(pair.Id, check.Date, check.Attempt, retryAt, failure!);
        }

        return schedule.Next(pair.Id, store.GetLatestCheck(pair.Id), timeProvider.GetUtcNow()).DueAt;
    }
}
