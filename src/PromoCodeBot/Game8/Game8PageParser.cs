using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using PromoCodeBot.Catalog;

namespace PromoCodeBot.Game8;

public sealed partial class Game8PageParser
{
    private const RegexOptions HeadingOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string LivestreamHeading = @"\AVersion [0-9]+(?:\.[0-9]+)* Livestream Codes\z";
    private const string ZzzCodeHeader = @"\A(?:[0-9]+(?:\.[0-9]+)* )?Code\z";
    private const string RedeemCodesHeader = @"\ARedeem Codes\z";
    private const string GlobalCodesHeader = @"\AGlobal Codes\z";

    /// <summary>Извлекает действующие и трансляционные коды из ожидаемой структуры статьи Game8.</summary>
    /// <remarks>При неоднозначных или неполных данных разбор завершается ошибкой, чтобы сохранить предыдущий каталог.</remarks>
    public PromoCodeSnapshot Parse(string html, PromoCodePair pair)
    {
        var petitPlanet = pair.Id == PromoCodePair.PetitPlanetGame8.Id;
        var genshinOrStarRail = pair.Id == PromoCodePair.GenshinImpactGame8.Id || pair.Id == PromoCodePair.HonkaiStarRailGame8.Id;
        if (!petitPlanet && !genshinOrStarRail && pair.Id != PromoCodePair.ZenlessZoneZeroGame8.Id)
        {
            throw new ArgumentException($"Unsupported Game8 pair '{pair.Id}'.", nameof(pair));
        }

        if (string.IsNullOrWhiteSpace(html))
        {
            throw new InvalidDataException("Game8 HTML is empty.");
        }

        using var document = new HtmlParser().ParseDocument(html);
        var articles = document.QuerySelectorAll(".archive-style-wrapper");
        if (articles.Length != 1)
        {
            throw new InvalidDataException("Game8 HTML must contain one article.");
        }

        var blocks = articles[0].QuerySelectorAll("h1, h2, h3, h4, table, p.a-paragraph, ul.a-list")
            .Where(block => block.ParentElement?.Closest("table") is null)
            .ToArray();

        var endOfCodeChapters = Array.FindIndex(blocks, block =>
            IsHeading(block, "h2, h3, h4", @"\b(?:How to Redeem|Expired|Inactive|Archive[ds]?)\b"));
        var codeChapters = endOfCodeChapters < 0 ? blocks : blocks[..endOfCodeChapters];
        var (livestreamCodes, streamBlocks) = genshinOrStarRail
            ? ReadSpecialProgram(blocks, codeChapters, pair)
            : ReadLivestream(blocks, codeChapters, pair);
        var active = FindActiveSection(blocks, codeChapters, streamBlocks, pair);
        var (activeCodes, activeNotes) = ReadSection(active, PromoCodeSection.Active, pair,
            pair.Id == PromoCodePair.ZenlessZoneZeroGame8.Id ? ZzzCodeHeader : RedeemCodesHeader);
        var alternativeNote = genshinOrStarRail ? null : activeNotes.FirstOrDefault(note =>
            ReadText(note).Contains("alternative codes", StringComparison.OrdinalIgnoreCase));
        var snapshot = BuildSnapshot(activeCodes.Concat(livestreamCodes), alternativeNote is null ? null : ReadText(alternativeNote));
        var archived = ReadArchivedKeys(blocks, pair);
        archived.ExceptWith(snapshot.Codes.Select(code => code.Key));
        return snapshot with { ArchivedKeys = archived };
    }

    private static HashSet<string> ReadArchivedKeys(IElement[] blocks, PromoCodePair pair)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inArchive = false;
        foreach (var block in blocks)
        {
            if (block.LocalName is "h1" or "h2")
            {
                inArchive = IsHeading(block, "h2", @"\bExpired\b.*\bCodes\b");
            }
            if (!inArchive)
            {
                continue;
            }

            if (block.LocalName == "ul" && pair.Game == GameId.HonkaiStarRail)
            {
                foreach (var link in block.QuerySelectorAll("li > a:first-child[href]"))
                {
                    var code = ReadText(link);
                    if (IsCode(code) && ReadWebUrl(pair.SourceUrl, link.GetAttribute("href")) == pair.GetRedemptionUrl(code))
                    {
                        keys.Add(code.ToUpperInvariant());
                    }
                }
            }

            if (block.LocalName != "table")
            {
                continue;
            }
            var rows = block.QuerySelectorAll("tr");
            var headers = rows.FirstOrDefault()?.Children.Select(ReadText).ToArray() ?? [];
            var column = Array.FindIndex(headers, text => Regex.IsMatch(text,
                $@"{ZzzCodeHeader}|{RedeemCodesHeader}|{GlobalCodesHeader}|\ACodes\z", HeadingOptions));
            if (column < 0 || !headers.Any(text => Regex.IsMatch(text, @"\ARewards?\z", HeadingOptions)))
            {
                continue;
            }
            foreach (var row in rows.Skip(1))
            {
                // У нескольких кодов ZZZ бывает общая ячейка наград с rowspan.
                if (row.Children.Length <= column || row.Children[column] is not { LocalName: "td" } cell ||
                    cell.HasAttribute("colspan"))
                {
                    continue;
                }
                var code = cell.QuerySelector("input.a-clipboard__textInput")?.GetAttribute("value")?.Trim() ?? ReadText(cell);
                // В архиве Genshin после кода может идти регион, в Star Rail встречается текстовый остаток тега.
                code = Regex.Replace(code, @"(?:\s*\((?:Asia|America|Europe) Only\)|/td>)\z", "", HeadingOptions);
                if (IsCode(code))
                {
                    keys.Add(code.ToUpperInvariant());
                }
            }
        }
        return keys;
    }

    private static IElement[] FindActiveSection(
        IElement[] blocks, IElement[] codeChapters, IElement[] streamBlocks, PromoCodePair pair)
    {
        // Ищем саму таблицу до инструкций и архива. Текст и уровень подзаголовка
        // меняются, а таблицы трансляций уже разобраны отдельно.
        var tables = codeChapters.Except(streamBlocks)
            .Where(block => block.LocalName == "table" && IsCodeTable(block)).ToArray();
        if (tables.Length != 1)
        {
            var detail = streamBlocks.Length == 0 ? "without a livestream heading" : "outside the livestream section";
            throw new InvalidDataException($"Game8 expected one active codes table, found {tables.Length} {detail}.");
        }

        var index = Array.IndexOf(blocks, tables[0]);
        if (FindBoundary(blocks, index, "h1", "h2") == blocks.Length)
        {
            throw new InvalidDataException("Game8 HTML ends before the active chapter boundary.");
        }

        ValidateActiveSection(codeChapters[..index], tables[0], pair);
        var end = FindBoundary(codeChapters, index, "h1", "h2", "h3", "h4", "table");
        return codeChapters[index..end];
    }

    private static void ValidateActiveSection(IElement[] beforeTable, IElement table, PromoCodePair pair)
    {
        var game = pair.Id == PromoCodePair.ZenlessZoneZeroGame8.Id ? @"\b(?:Zenless Zone Zero|ZZZ)\b"
            : pair.Id == PromoCodePair.HonkaiStarRailGame8.Id ? @"\b(?:Star Rail|HSR)\b"
            : $@"\b{Regex.Escape(pair.GameName)}\b";
        // Два заголовка одного уровня могут означать, что первая таблица потеряна.
        var previousTable = Array.FindLastIndex(beforeTable, block => block.LocalName == "table" && IsCodeTable(block));
        var headings = beforeTable[(previousTable + 1)..]
            .Where(block => block.LocalName is "h2" or "h3" or "h4")
            .Select(block => (Tag: block.LocalName, Text: ReadText(block))).ToArray();
        if (headings.Count(h => h.Tag == "h2" && Regex.IsMatch(h.Text, game, HeadingOptions) &&
            Regex.IsMatch(h.Text, @"\bcodes?\b", HeadingOptions)) > 1)
        {
            throw new InvalidDataException("Game8 has more than one heading for active codes.");
        }

        var chapter = Array.FindLastIndex(headings, heading => heading.Tag == "h2");
        var context = headings[Math.Max(0, chapter)..];
        var duplicate = context.Where(h => Regex.IsMatch(h.Text, @"\b(?:active|working|latest|new|current)\b.*\bcodes?\b", HeadingOptions))
            .GroupBy(h => h.Tag).Any(group => group.Count() > 1);
        if (context.Length == 0 || duplicate || context.Any(h => Regex.IsMatch(h.Text,
            @"\b(?:Live\s*stream|Special Program|Related Guides|Examples?|No Longer Working|Upcoming)\b", HeadingOptions)))
        {
            throw new InvalidDataException("Game8 could not verify the heading for all active codes.");
        }

        var redemptionHost = pair.GetRedemptionUrl("").Host;
        if (!context.Any(h => Regex.IsMatch(h.Text, game, HeadingOptions)) &&
            !table.QuerySelectorAll("td a[href*='code=']").Any(link =>
                ReadWebUrl(pair.SourceUrl, link.GetAttribute("href"))?.Host == redemptionHost))
        {
            throw new InvalidDataException($"Game8 could not identify {pair.GameName} in the active codes section.");
        }
    }

    private static IElement[] ReadChapter(IElement[] blocks, int heading)
    {
        var end = FindBoundary(blocks, heading, "h1", "h2");
        if (end == blocks.Length)
        {
            throw new InvalidDataException("Game8 HTML ends before the codes chapter boundary.");
        }

        return blocks[(heading + 1)..end];
    }

    private static PromoCodeSnapshot BuildSnapshot(IEnumerable<PromoCode> entries, string? alternativeNote)
    {
        if (alternativeNote?.Length > 8192)
        {
            throw new InvalidDataException("Game8 alternative note exceeds the limit.");
        }

        var budget = new CatalogBudget("Game8");
        // Код может встречаться в обеих секциях: объединяем записи по ключу, не теряя награды и метаданные.
        var codes = new Dictionary<string, PromoCode>(StringComparer.OrdinalIgnoreCase);
        foreach (var code in entries)
        {
            var repeated = codes.TryGetValue(code.Key, out var previous);
            budget.Add(code, repeated ? codes.Count : codes.Count + 1);
            codes[code.Key] = previous is null ? code : Merge(previous, code);
        }

        return new PromoCodeSnapshot(codes.Values.ToArray(), alternativeNote);
    }

    private static bool IsCodeTable(IElement table)
    {
        var headers = table.QuerySelector("tr")?.Children.Select(ReadText).ToArray() ?? [];
        return table.QuerySelector("input.a-clipboard__textInput") is not null ||
            (headers.Any(text => Regex.IsMatch(text, @"\ARewards?\z", HeadingOptions)) &&
                headers.Any(text => Regex.IsMatch(text, $"{ZzzCodeHeader}|{RedeemCodesHeader}|{GlobalCodesHeader}", HeadingOptions)));
    }

    private static int FindHeading(IElement[] blocks, string tag, string pattern, string description, bool required = true)
    {
        var index = Array.FindIndex(blocks, block => IsHeading(block, tag, pattern));
        if (index < 0 ? required : Array.FindIndex(blocks, index + 1, block => IsHeading(block, tag, pattern)) >= 0)
        {
            throw new InvalidDataException($"Game8 HTML must contain one heading for {description}.");
        }

        return index;
    }

    private static bool IsHeading(IElement block, string tag, string pattern) =>
        block.Matches(tag) && Regex.IsMatch(ReadText(block), pattern, HeadingOptions);

    private static int FindBoundary(IElement[] blocks, int start, params string[] headings)
    {
        var boundary = Array.FindIndex(blocks, start + 1, block => headings.Contains(block.LocalName));
        return boundary < 0 ? blocks.Length : boundary;
    }

    private static Uri? ReadWebUrl(Uri articleUrl, string? value) =>
        !string.IsNullOrWhiteSpace(value) && Uri.TryCreate(articleUrl, value.Trim(), out var url) &&
        url.Scheme is "http" or "https" ? url : null;

    private static PromoCode Merge(PromoCode first, PromoCode second)
    {
        if (first.Region is not null && second.Region is not null &&
            !first.Region.Equals(second.Region, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Game8 lists contradictory regions for {first.Code}.");
        }

        if (first.ExpiresAt is not null && second.ExpiresAt is not null && first.ExpiresAt != second.ExpiresAt)
        {
            throw new InvalidDataException($"Game8 lists contradictory expiry times for {first.Code}.");
        }

        if (first.SourceDateAdded is not null && second.SourceDateAdded is not null && first.SourceDateAdded != second.SourceDateAdded)
        {
            throw new InvalidDataException($"Game8 lists contradictory added dates for {first.Code}.");
        }

        return first with
        {
            Region = first.Region ?? second.Region,
            Rewards = MergeRewards(first, second),
            Sections = first.Sections | second.Sections,
            Note = first.Note ?? second.Note,
            ExpiresAt = first.ExpiresAt ?? second.ExpiresAt,
            SourceDateAdded = first.SourceDateAdded ?? second.SourceDateAdded,
            DeclaredExpired = first.DeclaredExpired || second.DeclaredExpired
        };
    }

    private static PromoCodeReward[] MergeRewards(PromoCode first, PromoCode second)
    {
        var remaining = second.Rewards.ToList();
        var rewards = new List<PromoCodeReward>(first.Rewards.Count);
        foreach (var reward in first.Rewards)
        {
            var index = remaining.FindIndex(item => item.Quantity == reward.Quantity &&
                item.Name.Equals(reward.Name, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                throw new InvalidDataException($"Game8 lists contradictory rewards for {first.Code}.");
            }

            var match = remaining[index];
            remaining.RemoveAt(index);
            rewards.Add(reward with { ImageUrl = reward.ImageUrl ?? match.ImageUrl });
        }

        if (remaining.Count > 0)
        {
            throw new InvalidDataException($"Game8 lists contradictory rewards for {first.Code}.");
        }

        return rewards.ToArray();
    }

    internal static string ReadText(IElement element) => NormalizeSpace(element.TextContent);

    private static string NormalizeSpace(string value) => Regex.Replace(value, @"\s+", " ").Trim();
}
