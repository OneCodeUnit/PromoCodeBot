using PromoCodeBot.Storage;

namespace PromoCodeBot.Scheduling;

public sealed record ScheduledCheck(DateOnly Date, int Attempt, DateTimeOffset DueAt);

public sealed class DailyCheckSchedule(TimeOnly checkTime, TimeZoneInfo timeZone)
{
    public const int MaxAttempts = 6;

    public ScheduledCheck Next(CheckCycle? latest, DateTimeOffset now)
    {
        if (latest is null)
        {
            return new ScheduledCheck(DailyTime.LocalDate(now, timeZone), 1, now);
        }

        var dueDate = LatestDueDate(now);
        if (dueDate > latest.Date)
        {
            return new ScheduledCheck(dueDate, 1, now);
        }

        var nextDate = latest.Date.AddDays(1);
        var nextDaily = DailyTime.On(nextDate, checkTime, timeZone);
        if (latest.Result == CheckResult.Retry && latest.NextAttemptAt is { } retry && retry < nextDaily)
        {
            return new ScheduledCheck(latest.Date, latest.Attempt + 1, retry);
        }

        return new ScheduledCheck(nextDate, 1, nextDaily);
    }

    public ScheduledCheck CoalesceAtCompletion(ScheduledCheck running, DateTimeOffset finishedAt)
    {
        var dueDate = LatestDueDate(finishedAt);
        return dueDate > running.Date ? new ScheduledCheck(dueDate, 1, running.DueAt) : running;
    }

    private DateOnly LatestDueDate(DateTimeOffset now)
    {
        var today = DailyTime.LocalDate(now, timeZone);
        return DailyTime.On(today, checkTime, timeZone) <= now ? today : today.AddDays(-1);
    }
}
