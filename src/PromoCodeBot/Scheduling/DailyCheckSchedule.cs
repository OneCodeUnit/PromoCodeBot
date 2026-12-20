using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using PromoCodeBot.Storage;

namespace PromoCodeBot.Scheduling;

public sealed record ScheduledCheck(DateOnly Date, int Attempt, DateTimeOffset DueAt);

public sealed class DailyCheckSchedule(TimeOnly checkTime, TimeZoneInfo timeZone, Func<string, DateOnly, TimeSpan> offsetForDate)
{
    public const int MaxAttempts = 6;
    private const int MaxOffsetSeconds = 60 * 60;

    /// <summary>Создаёт расписание с устойчивым суточным разбросом на основе секрета, источника и даты.</summary>
    public static DailyCheckSchedule WithJitter(TimeOnly checkTime, TimeZoneInfo timeZone, byte[] seed) =>
        new(checkTime, timeZone, (pairId, date) =>
        {
            var input = Encoding.UTF8.GetBytes(FormattableString.Invariant($"{date.DayNumber}:{pairId}"));
            var hash = HMACSHA256.HashData(seed, input);
            var offset = (int)(BinaryPrimitives.ReadUInt64LittleEndian(hash) % (2 * MaxOffsetSeconds + 1)) - MaxOffsetSeconds;
            return TimeSpan.FromSeconds(offset);
        });

    /// <summary>Выбирает ближайшую проверку: первую, повторную после сбоя или плановую на следующий день.</summary>
    public ScheduledCheck Next(string pairId, CheckCycle? latest, DateTimeOffset now)
    {
        var next = NextScheduled(pairId, latest, now);
        // Запрет на ранний запрос действует и при переходе к следующему суточному циклу.
        return latest?.RetryAfter is { } retryAfter && retryAfter > next.DueAt
            ? next with { DueAt = retryAfter }
            : next;
    }

    private ScheduledCheck NextScheduled(string pairId, CheckCycle? latest, DateTimeOffset now)
    {
        var dueDate = LatestDueDate(pairId, now);
        if (latest is null)
        {
            var today = DailyTime.LocalDate(now, timeZone);
            return new ScheduledCheck(dueDate > today ? dueDate : today, 1, now);
        }

        if (dueDate > latest.Date)
        {
            return new ScheduledCheck(dueDate, 1, now);
        }

        var nextDate = latest.Date.AddDays(1);
        var nextDaily = PlanTime(pairId, nextDate);
        if (latest.Result == CheckResult.Retry && latest.NextAttemptAt is { } retry && retry < nextDaily)
        {
            return new ScheduledCheck(latest.Date, latest.Attempt + 1, retry);
        }

        return new ScheduledCheck(nextDate, 1, nextDaily);
    }

    public ScheduledCheck CoalesceAtCompletion(string pairId, ScheduledCheck running, DateTimeOffset finishedAt)
    {
        // Если проверка длилась через плановый слот, следующий запуск относится к уже наступившему циклу.
        var dueDate = LatestDueDate(pairId, finishedAt);
        return dueDate > running.Date ? new ScheduledCheck(dueDate, 1, running.DueAt) : running;
    }

    private DateOnly LatestDueDate(string pairId, DateTimeOffset now)
    {
        // A daily cycle can start on either side of its calendar date when its slot crosses midnight.
        var date = DailyTime.LocalDate(now, timeZone).AddDays(1);
        while (PlanTime(pairId, date) > now)
        {
            date = date.AddDays(-1);
        }

        return date;
    }

    private DateTimeOffset PlanTime(string pairId, DateOnly date) =>
        DailyTime.On(date, checkTime, timeZone) + offsetForDate(pairId, date);
}
