using PromoCodeBot.Catalog;
using PromoCodeBot.Scheduling;
using PromoCodeBot.Storage;

namespace PromoCodeBot.Game8;

public sealed class ScheduledGame8Check(
    PromoCodePair pair,
    Game8PageClient client,
    Game8PageParser parser,
    PromoCodeStore store,
    DailyCheckSchedule schedule,
    TimeProvider timeProvider,
    ILogger<ScheduledGame8Check> logger)
{
    public async Task<DateTimeOffset> RunIfDueAsync(CancellationToken stoppingToken)
    {
        var now = timeProvider.GetUtcNow();
        var check = schedule.Next(pair.Id, store.GetLatestCheck(pair.Id), now);
        if (check.DueAt > now)
        {
            return check.DueAt;
        }

        PromoCodeSnapshot? snapshot = null;
        string? failure = null;
        try
        {
            var html = await client.GetHtmlAsync(pair, stoppingToken);
            snapshot = parser.Parse(html, pair.SourceUrl);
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
            store.ApplySnapshot(pair.Id, check.Date, check.Attempt, snapshot);
            logger.LogInformation("Checked {PairId} for {CycleDate} on attempt {Attempt}.", pair.Id, check.Date, check.Attempt);
        }
        else
        {
            var retryAt = check.Attempt < DailyCheckSchedule.MaxAttempts ? finishedAt.AddHours(1) : (DateTimeOffset?)null;
            store.RecordCheckFailure(pair.Id, check.Date, check.Attempt, retryAt, failure!);
            logger.LogWarning("Check of {PairId} for {CycleDate} failed on attempt {Attempt}: {Reason}",
                pair.Id, check.Date, check.Attempt, failure);
        }

        return schedule.Next(pair.Id, store.GetLatestCheck(pair.Id), timeProvider.GetUtcNow()).DueAt;
    }
}
