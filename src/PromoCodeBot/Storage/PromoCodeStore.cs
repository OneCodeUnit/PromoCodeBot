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
    DateOnly Date, int Attempt, DateTimeOffset FinishedAt, DateTimeOffset? NextAttemptAt, CheckResult Result, string? Diagnostic,
    DateTimeOffset? RetryAfter = null, DateTimeOffset? FallbackRetryAfter = null);

public sealed partial class PromoCodeStore(
    SqliteDatabase database, TimeProvider timeProvider, TimeZoneInfo timeZone, ILogger<PromoCodeStore>? logger = null)
{
    /// <summary>Возвращает последний сохранённый результат проверки источника.</summary>
    public CheckCycle? GetLatestCheck(string pairId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadLatestCheck(transaction, pairId);
    }

    /// <summary>Сохраняет сбой попытки и время повтора, если запись не вытеснена более новой попыткой.</summary>
    public bool RecordCheckFailure(string pairId, DateOnly cycle, int attempt, DateTimeOffset? nextAttemptAt, string diagnostic,
        DateTimeOffset? retryAfter = null, DateTimeOffset? fallbackRetryAfter = null)
    {
        ValidateAttempt(attempt);
        if (attempt == DailyCheckSchedule.MaxAttempts && nextAttemptAt is not null)
        {
            throw new ArgumentException("The sixth attempt cannot schedule a retry.", nameof(nextAttemptAt));
        }

        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (!CanRecordAttempt(ReadLatestCheck(transaction, pairId), cycle, attempt))
        {
            logger?.LogInformation("SQLite ignored an obsolete check failure for {PairId}, cycle {CycleDate}, attempt {Attempt}.",
                pairId, cycle, attempt);
            return false;
        }

        var result = nextAttemptAt is null ? "failed" : "retry";
        WriteCheck(transaction, pairId, cycle, attempt, timeProvider.GetUtcNow(), result, nextAttemptAt, diagnostic,
            retryAfter, fallbackRetryAfter);
        transaction.Commit();
        logger?.LogInformation(
            "SQLite recorded {Result} for {PairId}, cycle {CycleDate}, attempt {Attempt}. Next attempt (UTC): {NextAttemptAt:O}. Existing catalog retained.",
            result, pairId, cycle, attempt, nextAttemptAt);
        return true;
    }

    private static CheckCycle? ReadLatestCheck(SqliteTransaction transaction, string pairId)
    {
        using var command = transaction.Command(
            """
            SELECT cycle_date, attempt, finished_utc, next_attempt_utc, result, diagnostic, retry_after_utc, fallback_retry_after_utc
            FROM checks WHERE pair_id = $pair ORDER BY cycle_date DESC LIMIT 1;
            """, ("$pair", pairId));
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
            reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.ReadUtc(6),
            reader.IsDBNull(7) ? null : reader.ReadUtc(7));
    }

    private static bool CanRecordAttempt(CheckCycle? latest, DateOnly cycle, int attempt) =>
        latest is null || latest.Date < cycle ||
        (latest.Date == cycle && latest.Result == CheckResult.Retry && latest.Attempt < attempt);

    private static void ValidateAttempt(int attempt)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(attempt, DailyCheckSchedule.MaxAttempts);
    }

    private static void WriteCheck(SqliteTransaction transaction, string pairId, DateOnly date, int attempt,
        DateTimeOffset now, string result, DateTimeOffset? nextAttemptAt = null, string? diagnostic = null,
        DateTimeOffset? retryAfter = null, DateTimeOffset? fallbackRetryAfter = null)
    {
        using var command = transaction.Command(
            """
            UPDATE checks
            SET result = 'failed', next_attempt_utc = NULL
            WHERE pair_id = $pair AND cycle_date < $date AND result = 'retry';

            INSERT INTO checks (pair_id, cycle_date, attempt, next_attempt_utc, finished_utc, result, diagnostic,
                                retry_after_utc, fallback_retry_after_utc)
            VALUES ($pair, $date, $attempt, $next, $now, $result, $diagnostic, $retryAfter,
                    COALESCE($fallbackRetryAfter, (SELECT fallback_retry_after_utc FROM checks
                            WHERE pair_id = $pair ORDER BY cycle_date DESC LIMIT 1)))
            ON CONFLICT (pair_id, cycle_date) DO UPDATE SET
                attempt = excluded.attempt,
                next_attempt_utc = excluded.next_attempt_utc,
                retry_after_utc = excluded.retry_after_utc,
                fallback_retry_after_utc = excluded.fallback_retry_after_utc,
                finished_utc = excluded.finished_utc,
                result = excluded.result,
                diagnostic = excluded.diagnostic;
            """, ("$pair", pairId), ("$date", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ("$attempt", attempt), ("$next", nextAttemptAt?.UtcTicks), ("$now", now.UtcTicks),
            ("$result", result), ("$diagnostic", diagnostic), ("$retryAfter", retryAfter?.UtcTicks),
            ("$fallbackRetryAfter", fallbackRetryAfter?.UtcTicks));
        command.ExecuteNonQuery();
    }
}
