using System.Globalization;
using System.Text.RegularExpressions;

namespace PromoCodeBot.Game8;

internal static class Game8Deadline
{
    private static readonly string[] DateFormats = ["MMMM d, yyyy", "MMMM dd, yyyy", "MMM d, yyyy", "MMM dd, yyyy", "M/d/yyyy"];
    private static readonly string[] TimeFormats = ["h:mm tt", "hh:mm tt", "H:mm", "HH:mm"];

    public static bool TryParse(string dateField, string timeField, out DateTimeOffset deadline)
    {
        deadline = default;
        if (!DateOnly.TryParseExact(dateField, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
            !TryReadTime(timeField, out var time, out var offset))
        {
            return false;
        }

        var local = date.ToDateTime(time);
        var utcTicks = local.Ticks - offset.Ticks;
        if (utcTicks < DateTime.MinValue.Ticks || utcTicks > DateTime.MaxValue.Ticks)
        {
            return false;
        }

        deadline = new DateTimeOffset(local, offset);
        return true;
    }

    private static bool TryReadTime(string field, out TimeOnly time, out TimeSpan offset)
    {
        time = default;
        offset = TimeSpan.Zero;
        var match = Regex.Match(field,
            @"\A(?<time>.+?)\s*\(UTC\s*(?:(?<sign>[+-])(?<hour>[0-9]{1,2})(?::(?<minute>[0-9]{2}))?)?\)\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success || !TimeOnly.TryParseExact(match.Groups["time"].Value, TimeFormats,
                CultureInfo.InvariantCulture, DateTimeStyles.None, out time))
        {
            return false;
        }

        _ = int.TryParse(match.Groups["hour"].Value, CultureInfo.InvariantCulture, out var hours);
        _ = int.TryParse(match.Groups["minute"].Value, CultureInfo.InvariantCulture, out var minutes);
        if (hours > 14 || minutes >= 60 || (hours == 14 && minutes != 0))
        {
            return false;
        }

        var totalMinutes = hours * 60 + minutes;
        offset = TimeSpan.FromMinutes(match.Groups["sign"].Value == "-" ? -totalMinutes : totalMinutes);
        return true;
    }
}
