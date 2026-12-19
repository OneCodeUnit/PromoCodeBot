using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using PromoCodeBot.Catalog;

namespace PromoCodeBot.Game8;

public sealed partial class Game8PageParser
{    private static (PromoCode[] Codes, IElement[] Notes) ReadSection(
        IElement[] blocks, PromoCodeSection section, PromoCodePair pair, string codePattern)
    {
        var tableIndex = Array.FindIndex(blocks, block => block.LocalName == "table");
        if (tableIndex < 0 || blocks.Count(block => block.LocalName == "table") != 1)
        {
            throw new InvalidDataException($"Game8 {section} section must contain one codes table.");
        }

        var rows = blocks[tableIndex].QuerySelectorAll("tr").ToArray();
        if (rows.Length < 2)
        {
            throw new InvalidDataException($"Game8 {section} section has no code rows or verified empty marker.");
        }

        var headers = rows[0].Children.Select(ReadText).ToArray();
        var codeColumn = Array.FindIndex(headers, text => Regex.IsMatch(text, codePattern, HeadingOptions));
        var starRail = pair.Id == PromoCodePair.HonkaiStarRailGame8.Id;
        var rewardsPattern = starRail ? @"\ARewards?\z" : @"\ARewards\z";
        var rewardsColumn = Array.FindIndex(headers, text => Regex.IsMatch(text, rewardsPattern, HeadingOptions));
        if (headers.Length != 2 || codeColumn < 0 || rewardsColumn < 0 ||
            rows[0].Children.Any(cell => cell.LocalName != "th" || HasSpans(cell)))
        {
            var codeHeader = codePattern switch
            {
                RedeemCodesHeader => "Redeem Codes",
                GlobalCodesHeader => "Global Codes",
                _ => "Code"
            };
            throw new InvalidDataException($"Game8 {section} table must have {codeHeader} and {(starRail ? "Reward" : "Rewards")} columns.");
        }

        // Каждая строка проверяется отдельно, а номер строки добавляется к ошибке для диагностики изменений сайта.
        var codes = new List<PromoCode>(rows.Length - 1);
        for (var index = 1; index < rows.Length; index++)
        {
            try
            {
                var cells = rows[index].Children;
                if (cells.Length != headers.Length || cells.Any(cell => cell.LocalName != "td" || HasSpans(cell)))
                {
                    throw new InvalidDataException("Expected one cell per column.");
                }

                codes.Add(ReadRow(cells[codeColumn], cells[rewardsColumn], section, pair));
            }
            catch (InvalidDataException exception)
            {
                throw new InvalidDataException($"Game8 {section} table row {index}: {exception.Message}", exception);
            }
        }

        return (codes.ToArray(), blocks[(tableIndex + 1)..].Where(block => block.LocalName == "p").ToArray());
    }

    private static bool HasSpans(IElement cell) => cell.HasAttribute("colspan") || cell.HasAttribute("rowspan");

    private static PromoCode ReadRow(IElement codeCell, IElement rewardsCell, PromoCodeSection section, PromoCodePair pair)
    {
        var inputs = codeCell.QuerySelectorAll("input.a-clipboard__textInput");
        var code = inputs.Length == 1 ? NormalizeSpace(inputs[0].GetAttribute("value") ?? "") : "";
        if (!IsCode(code))
        {
            throw new InvalidDataException("Expected one clipboard input with an alphanumeric code.");
        }

        var widget = codeCell.Children.First(child => child == inputs[0] || child.Contains(inputs[0]));
        if (rewardsCell.Children.Length == 0 || rewardsCell.ChildNodes.OfType<IText>().Any(text => !string.IsNullOrWhiteSpace(text.TextContent)) ||
            rewardsCell.Children.Any(element => !element.Matches("div.align")))
        {
            throw new InvalidDataException($"Unrecognized rewards for {code}.");
        }

        var petitPlanet = pair.Id == PromoCodePair.PetitPlanetGame8.Id;
        var rewardBlocks = rewardsCell.Children.AsEnumerable();
        if (pair.Id == PromoCodePair.HonkaiStarRailGame8.Id)
        {
            // Game8 дополняет строки Star Rail пустыми блоками до одинакового числа наград.
            rewardBlocks = rewardBlocks.Where(reward => reward.Children.Length > 0 || !string.IsNullOrWhiteSpace(reward.TextContent));
        }

        var rewards = rewardBlocks.Select(reward => petitPlanet
            ? ReadPetitPlanetReward(reward, pair.SourceUrl)
            : ReadReward(reward, pair.SourceUrl)).ToArray();
        if (rewards.Length == 0)
        {
            throw new InvalidDataException($"Expected at least one reward for {code}.");
        }

        var region = pair.Id == PromoCodePair.ZenlessZoneZeroGame8.Id ? ReadRegion(codeCell, widget) : null;
        var (added, expiry) = petitPlanet || pair.Id == PromoCodePair.GenshinImpactGame8.Id
            ? ReadCodeDates(codeCell, widget) : default;
        return new PromoCode(code, code.ToUpperInvariant(), region,
            rewards, section, Note: null, ExpiresAt: expiry, DeclaredExpired: false)
        {
            SourceDateAdded = added
        };
    }

    private static bool IsCode(string code) => code.Length is > 0 and <= 128 && code.All(char.IsAsciiLetterOrDigit);

    private static string? ReadRegion(IElement codeCell, IElement widget)
    {
        var region = NormalizeSpace(string.Concat(codeCell.ChildNodes
            .SkipWhile(node => node != widget)
            .Skip(1)
            .TakeWhile(node => node is not IElement { LocalName: "a" })
            .OfType<IText>()
            .Select(node => node.TextContent)));
        return region.Length == 0 ? null : region;
    }

    private static (string? Added, DateTimeOffset? Expiry) ReadCodeDates(IElement codeCell, IElement widget)
    {
        // Метки могут идти в любом порядке, в одной строке или через <br>.
        var text = string.Join(" ", codeCell.ChildNodes
            .Where(node => node != widget && node is not IElement { LocalName: "a" })
            .Select(node => node is IElement { LocalName: "br" } ? "\n" : NormalizeSpace(node.TextContent)));
        var labels = Regex.Matches(text, @"\b(?:(?<added>Date +Added)|Expiry|Expires|Expiration Date)\b", HeadingOptions);
        string? added = null;
        string? expiry = null;
        for (var index = 0; index < labels.Count; index++)
        {
            var label = labels[index];
            var end = index + 1 < labels.Count ? labels[index + 1].Index : text.Length;
            var field = text[(label.Index + label.Length)..end];
            var value = NormalizeSpace(field.Split('\n', 2)[0]);
            if (label.Groups["added"].Success)
            {
                var date = Regex.Match(value, @"\A:\s*([0-9]{1,2}/[0-9]{1,2})(?:\s*\(NEW\))?\z", HeadingOptions);
                if (added is not null || !date.Success ||
                    !DateOnly.TryParseExact($"2000/{date.Groups[1].Value}", "yyyy/M/d",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var monthDay))
                {
                    throw new InvalidDataException("Expected one valid month/day next to Date Added.");
                }

                added = monthDay.ToString("MM-dd", CultureInfo.InvariantCulture);
                continue;
            }

            if (expiry is not null)
            {
                throw new InvalidDataException("Expected only one expiry field.");
            }

            expiry = value;
        }

        return (added, ReadExpiry(expiry));
    }

    private static DateTimeOffset? ReadExpiry(string? value)
    {
        if (value is null || Regex.IsMatch(value, @"\A:\s*Unknown\z", HeadingOptions))
        {
            return null;
        }

        var fields = Regex.Match(value, @"\A:\s*(\S+) (.+)\z");
        if (!fields.Success || !Game8Deadline.TryParse(fields.Groups[1].Value, fields.Groups[2].Value, out var deadline))
        {
            throw new InvalidDataException("Expected an expiry date and time with a UTC offset or Unknown.");
        }

        return deadline;
    }
}
