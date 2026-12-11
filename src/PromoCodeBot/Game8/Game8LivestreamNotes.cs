using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using PromoCodeBot.Catalog;

namespace PromoCodeBot.Game8;

internal static class Game8LivestreamNotes
{
    private const RegexOptions TextOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string ExpiryWording =
        @"(?:expir(?:e[sd]?|ation(?: date| time)?)|(?:valid|redeemable|available|redeemed|used) (?:through|until))";
    private static readonly string[] DateFormats = ["MMMM d, yyyy", "MMMM dd, yyyy", "MMM d, yyyy", "MMM dd, yyyy"];
    private static readonly string[] TimeFormats = ["h:mm tt", "hh:mm tt", "H:mm", "HH:mm"];

    public static (string Note, DateTimeOffset Deadline) ReadSharedDeadline(IElement[] chapter)
    {
        var notes = chapter.Where(block => block.LocalName == "p")
            .Select(Game8PageParser.ReadText)
            .Where(text => Regex.IsMatch(text, @"\b(?:livestream|special program) (?:redeem )?codes\b", TextOptions) &&
                Regex.IsMatch(text, @"\b(?:expir\w*|(?:can(?:not| be)|must be) redeemed)\b", TextOptions))
            .ToArray();
        if (notes.Length == 1)
        {
            var fields = Regex.Match(notes[0],
                @"\b(?<date>[A-Za-z]+ [0-9]{1,2}, [0-9]{4}) at (?<time>[0-9]{1,2}:[0-9]{2}(?: [AP]M)?)\s*\(?(?<zone>UTC(?:\s*[+-][0-9]{1,2}(?::[0-9]{2})?)?)\)?[.!]?\z",
                TextOptions);
            if (fields.Success && TryReadDeadline(fields.Groups["date"].Value,
                $"{fields.Groups["time"].Value} ({fields.Groups["zone"].Value})", out var deadline))
            {
                return (notes[0], deadline);
            }
        }

        throw new InvalidDataException("Game8 must list one readable deadline for the special program codes.");
    }

    /// <summary>Дополняет код пояснениями и сроком действия из текста под таблицей трансляционных кодов.</summary>
    /// <remarks>Отсутствующее или противоречивое объяснение считается ошибкой, чтобы не выдавать неверный срок действия.</remarks>
    public static PromoCode Apply(PromoCode code, IElement[] notes)
    {
        var paragraphs = notes.Where(note => note.QuerySelectorAll("b").Any(bold =>
            Game8PageParser.ReadText(bold).Equals(code.Key, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (paragraphs.Length == 0)
        {
            throw new InvalidDataException($"Game8 has no livestream explanation for {code.Code}.");
        }

        var deadlines = new HashSet<DateTimeOffset>();
        var texts = new List<string>(paragraphs.Length);
        var declaredExpired = false;
        foreach (var paragraph in paragraphs)
        {
            var text = Game8PageParser.ReadText(paragraph);
            texts.Add(text);
            var expired = Regex.IsMatch(text, @"\b(?:expired|no longer (?:valid|redeemable|available))\b", TextOptions) &&
                !Regex.IsMatch(text, @"\b(?:not|never) (?:yet )?expired\b", TextOptions);
            var expires = Regex.IsMatch(text, $@"\b{ExpiryWording}\b", TextOptions);
            var parsed = ReadDeadlines(paragraph).ToArray();
            if (expires && !expired && parsed.Length == 0)
            {
                throw new InvalidDataException($"Game8 lists an unreadable expiry time for {code.Code}.");
            }

            deadlines.UnionWith(parsed);
            declaredExpired |= expired;
        }

        if (deadlines.Count > 1)
        {
            throw new InvalidDataException($"Game8 lists contradictory expiry times for {code.Code}.");
        }

        return code with
        {
            Note = string.Join(" ", texts.Distinct()),
            ExpiresAt = deadlines.Count == 1 ? deadlines.Single() : null,
            DeclaredExpired = declaredExpired
        };
    }

    private static IEnumerable<DateTimeOffset> ReadDeadlines(IElement paragraph)
    {
        // Дата и время в статье находятся в соседних выделенных полях; срок сохраняется с исходным UTC-смещением.
        var fields = paragraph.QuerySelectorAll("b");
        for (var index = 0; index + 1 < fields.Length; index++)
        {
            var dateField = fields[index];
            var introduction = dateField.PreviousSibling?.TextContent ?? "";
            if (Regex.IsMatch(introduction.TrimEnd(), $@"\b{ExpiryWording}(?:\s+(?:on|at|is))*\s*:?\z", TextOptions) &&
                TryReadDeadline(Game8PageParser.ReadText(dateField), Game8PageParser.ReadText(fields[index + 1]), out var deadline))
            {
                yield return deadline;
            }
        }
    }

    private static bool TryReadDeadline(string dateField, string timeField, out DateTimeOffset deadline)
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
            TextOptions);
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
