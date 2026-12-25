using System.Net;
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
    // Пять пауз занимают 21 час, оставляя время для шестой попытки до следующего цикла.
    private static ReadOnlySpan<int> AcceptedRetryHours => [1, 2, 4, 6, 8];

    private readonly Dictionary<string, IPromoCodeSource> sources =
        configuredSources.ToDictionary(source => source.SourceId, StringComparer.Ordinal);

    private sealed record Result(string Site, PromoCodeSnapshot? Snapshot, string? Error = null,
        bool Accepted = false, DateTimeOffset? RetryAfter = null);

    public async Task<DateTimeOffset> RunIfDueAsync(PromoGame game, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var pages = game.Pages.Where(page => sources.ContainsKey(page.SourceId)).ToArray();
        if (pages.Length == 0)
        {
            throw new InvalidOperationException($"No sources for {game.Id}.");
        }

        var delays = store.ReadDelays(game.Id);
        var now = timeProvider.GetUtcNow();
        var check = schedule.Next(game.Id, store.GetLatestCheck(game.Id), now);
        var due = Due(check);
        if (due > now)
        {
            return due;
        }

        logger.LogInformation("Checking {GameId}, cycle {CycleDate}, attempt {Attempt}.", game.Id, check.Date, check.Attempt);
        var results = await Task.WhenAll(pages.Where(page => Allowed(page, check) <= now)
            .Select(page => ReadAsync(game, page, token)));
        token.ThrowIfCancellationRequested();
        now = timeProvider.GetUtcNow();
        check = schedule.CoalesceAtCompletion(game.Id, check, now);
        foreach (var result in results)
        {
            var hours = result.Accepted && check.Attempt < DailyCheckSchedule.MaxAttempts
                ? AcceptedRetryHours[check.Attempt - 1] : 1;
            delays[result.Site] = new(result.Site, result.RetryAfter, result.Error == null ? null : now.AddHours(hours));
        }

        var valid = results.Where(result => result.Snapshot != null).ToArray();
        var failure = string.Join(" ", results.Select(result => result.Error));
        if (valid.Length > 0)
        {
            var snapshot = CatalogMerge.Combine(valid.Select(result => (result.Site, result.Snapshot!)), now,
                () => logger.LogWarning("Conflicting code status for {GameId}.", game.Id));
            try
            {
                store.ApplySnapshot(game.Id, check.Date, check.Attempt, snapshot, delays.Values.ToArray());
                return Due(schedule.Next(game.Id, store.GetLatestCheck(game.Id), timeProvider.GetUtcNow()));
            }
            catch (InvalidDataException ex)
            {
                failure = ex.Message;
                foreach (var item in valid)
                {
                    delays[item.Site] = new(item.Site, null, now.AddHours(1));
                }
            }
        }

        var retry = check.Attempt < DailyCheckSchedule.MaxAttempts
            ? pages.Min(page => Allowed(page, check with { Attempt = check.Attempt + 1 })) : (DateTimeOffset?)null;
        store.RecordCheckFailure(game.Id, check.Date, check.Attempt, retry, failure, delays.Values.ToArray());
        return Due(schedule.Next(game.Id, store.GetLatestCheck(game.Id), timeProvider.GetUtcNow()));

        DateTimeOffset Due(ScheduledCheck slot) => pages.Min(page => Allowed(page, slot));

        DateTimeOffset Allowed(SourcePage page, ScheduledCheck slot)
        {
            var limit = delays.GetValueOrDefault(page.SourceId);
            var at = slot.DueAt;
            if (slot.Attempt > 1 && limit?.NextAttempt is { } next && next > at)
            {
                at = next;
            }
            return limit?.RetryAfter is { } server && server > at ? server : at;
        }
    }

    private async Task<Result> ReadAsync(PromoGame game, SourcePage page, CancellationToken token)
    {
        var site = page.SourceId;
        try
        {
            var snapshot = await sources[site].ReadSnapshotAsync(game, token);
            logger.LogInformation("Parsed {CodeCount} codes for {GameId} on {Site}.", snapshot.Codes.Count, game.Id, site);
            return new(site, snapshot);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException ||
            ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            var reason = ex is OperationCanceledException ? $"{page.SourceName} request timed out." : ex.Message;
            logger.LogWarning("Check for {GameId} on {Site} failed: {Reason}", game.Id, site, reason);
            return new(site, null, reason, ex is HttpRequestException { StatusCode: HttpStatusCode.Accepted },
                (ex as SourceHttpException)?.RetryAfter(timeProvider.GetUtcNow()));
        }
    }
}
