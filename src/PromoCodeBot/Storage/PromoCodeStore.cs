using System.Globalization;
using Microsoft.Data.Sqlite;
using PromoCodeBot.Scheduling;

namespace PromoCodeBot.Storage;

public enum CheckResult
{
    Retry,
    Failed,
    Succeeded
}

public sealed record CheckCycle(
    DateOnly Date, int Attempt, DateTimeOffset FinishedAt, DateTimeOffset? NextAttemptAt, CheckResult Result, string? Diagnostic);

public sealed record SiteDelay(string Site, DateTimeOffset? RetryAfter, DateTimeOffset? NextAttempt);

public sealed partial class PromoCodeStore(
    SqliteDatabase database, TimeProvider timeProvider, TimeZoneInfo timeZone, ILogger<PromoCodeStore>? logger = null)
{
    /// <summary>Возвращает последний сохранённый результат проверки источника.</summary>
    public CheckCycle? GetLatestCheck(string gameId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadLatestCheck(transaction, gameId);
    }

    /// <summary>Сохраняет сбой попытки и время повтора, если запись не вытеснена более новой попыткой.</summary>
    public bool RecordCheckFailure(string gameId, DateOnly cycle, int attempt, DateTimeOffset? nextAttemptAt, string diagnostic,
        SiteDelay[]? delays = null)
    {
        ValidateAttempt(attempt);
        if (attempt == DailyCheckSchedule.MaxAttempts && nextAttemptAt is not null)
        {
            throw new ArgumentException("The sixth attempt cannot schedule a retry.", nameof(nextAttemptAt));
        }

        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (!CanRecordAttempt(ReadLatestCheck(transaction, gameId), cycle, attempt))
        {
            logger?.LogInformation("SQLite ignored an obsolete check failure for {GameId}, cycle {CycleDate}, attempt {Attempt}.",
                gameId, cycle, attempt);
            return false;
        }

        var result = nextAttemptAt is null ? "failed" : "retry";
        WriteCheck(transaction, gameId, cycle, attempt, timeProvider.GetUtcNow(), result, nextAttemptAt, diagnostic,
            delays);
        transaction.Commit();
        logger?.LogInformation(
            "SQLite recorded {Result} for {GameId}, cycle {CycleDate}, attempt {Attempt}. Next attempt (UTC): {NextAttemptAt:O}. Existing catalog retained.",
            result, gameId, cycle, attempt, nextAttemptAt);
        return true;
    }

    private static CheckCycle? ReadLatestCheck(SqliteTransaction transaction, string gameId)
    {
        using var command = transaction.Command(
            """
            SELECT cycle_date, attempt, finished_utc, next_attempt_utc, result, diagnostic
            FROM checks WHERE game_id = $pair ORDER BY cycle_date DESC LIMIT 1;
            """, ("$pair", gameId));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        var result = reader.GetString(4) switch
        {
            "retry" => CheckResult.Retry,
            "failed" => CheckResult.Failed,
            "succeeded" => CheckResult.Succeeded,
            var value => throw new InvalidDataException($"Unknown check result '{value}'.")
        };
        return new CheckCycle(DateOnly.ParseExact(reader.GetString(0), "yyyy-MM-dd", CultureInfo.InvariantCulture),
            reader.GetInt32(1), reader.ReadUtc(2), reader.IsDBNull(3) ? null : reader.ReadUtc(3), result,
            reader.IsDBNull(5) ? null : reader.GetString(5));
    }

    private static bool CanRecordAttempt(CheckCycle? latest, DateOnly cycle, int attempt) =>
        latest is null || latest.Date < cycle ||
        (latest.Date == cycle && latest.Result == CheckResult.Retry && latest.Attempt < attempt);

    private static void ValidateAttempt(int attempt)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(attempt, DailyCheckSchedule.MaxAttempts);
    }

    private static void WriteCheck(SqliteTransaction transaction, string gameId, DateOnly date, int attempt,
        DateTimeOffset now, string result, DateTimeOffset? nextAttemptAt = null, string? diagnostic = null,
        SiteDelay[]? delays = null)
    {
        using var command = transaction.Command(
            """
            UPDATE checks
            SET result = 'failed', next_attempt_utc = NULL
            WHERE game_id = $pair AND cycle_date < $date AND result = 'retry';

            INSERT INTO checks (game_id, cycle_date, attempt, next_attempt_utc, finished_utc, result, diagnostic)
            VALUES ($pair, $date, $attempt, $next, $now, $result, $diagnostic)
            ON CONFLICT (game_id, cycle_date) DO UPDATE SET
                attempt = excluded.attempt,
                next_attempt_utc = excluded.next_attempt_utc,
                finished_utc = excluded.finished_utc,
                result = excluded.result,
                diagnostic = excluded.diagnostic;
            """, ("$pair", gameId), ("$date", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ("$attempt", attempt), ("$next", nextAttemptAt?.UtcTicks), ("$now", now.UtcTicks),
            ("$result", result), ("$diagnostic", diagnostic));
        command.ExecuteNonQuery();
        foreach (var delay in delays ?? [])
        {
            using var save = transaction.Command("""
                INSERT INTO source_checks VALUES ($game, $site, $server, $next)
                ON CONFLICT(game_id, source_id) DO UPDATE SET retry_after_utc = excluded.retry_after_utc,
                    next_attempt_utc = excluded.next_attempt_utc;
                """, ("$game", gameId), ("$site", delay.Site), ("$server", delay.RetryAfter?.UtcTicks),
                ("$next", delay.NextAttempt?.UtcTicks));
            save.ExecuteNonQuery();
        }
    }

    internal Dictionary<string, SiteDelay> ReadDelays(string gameId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var query = transaction.Command(
            "SELECT source_id, retry_after_utc, next_attempt_utc FROM source_checks WHERE game_id = $id;", ("$id", gameId));
        using var reader = query.ExecuteReader();
        var result = new Dictionary<string, SiteDelay>();
        while (reader.Read())
        {
            var site = reader.GetString(0);
            result.Add(site, new(site, reader.IsDBNull(1) ? null : reader.ReadUtc(1), reader.IsDBNull(2) ? null : reader.ReadUtc(2)));
        }
        return result;
    }
}
