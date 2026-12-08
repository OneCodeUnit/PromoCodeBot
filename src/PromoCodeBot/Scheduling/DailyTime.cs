namespace PromoCodeBot.Scheduling;

internal static class DailyTime
{
    /// <summary>Находит календарную дату момента в заданном часовом поясе.</summary>
    public static DateOnly LocalDate(DateTimeOffset instant, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);

    /// <summary>Преобразует местную дату и время в UTC с обработкой пропуска и повтора часа при смене времени.</summary>
    public static DateTimeOffset On(DateOnly date, TimeOnly time, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(time);
        // При весеннем переходе местное время может не существовать: сдвигаемся к ближайшей допустимой минуте.
        while (zone.IsInvalidTime(local))
        {
            local = local.AddMinutes(1);
        }

        // При осеннем повторе часа выбирается больший UTC-сдвиг, то есть более ранний из двух моментов.
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    /// <summary>Находит ближайшее вхождение местного времени, которое не раньше заданного момента.</summary>
    public static DateTimeOffset AtOrAfter(DateTimeOffset instant, TimeOnly time, TimeZoneInfo zone)
    {
        var date = LocalDate(instant, zone);
        var today = On(date, time, zone);
        return today >= instant ? today : On(date.AddDays(1), time, zone);
    }

    /// <summary>Возвращает начало следующего местного часа в формате UTC.</summary>
    public static DateTimeOffset NextHour(DateTimeOffset instant, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(instant, zone);
        var next = new DateTime(local.Year, local.Month, local.Day, local.Hour, 0, 0).AddHours(1);
        return On(DateOnly.FromDateTime(next), TimeOnly.FromDateTime(next), zone);
    }
}
