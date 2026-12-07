namespace PromoCodeBot.Scheduling;

internal static class DailyTime
{
    public static DateOnly LocalDate(DateTimeOffset instant, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);

    public static DateTimeOffset On(DateOnly date, TimeOnly time, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(time);
        while (zone.IsInvalidTime(local))
        {
            local = local.AddMinutes(1);
        }

        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    public static DateTimeOffset AtOrAfter(DateTimeOffset instant, TimeOnly time, TimeZoneInfo zone)
    {
        var date = LocalDate(instant, zone);
        var today = On(date, time, zone);
        return today >= instant ? today : On(date.AddDays(1), time, zone);
    }

    public static DateTimeOffset NextHour(DateTimeOffset instant, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(instant, zone);
        var next = new DateTime(local.Year, local.Month, local.Day, local.Hour, 0, 0).AddHours(1);
        return On(DateOnly.FromDateTime(next), TimeOnly.FromDateTime(next), zone);
    }
}
