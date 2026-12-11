using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using PromoCodeBot.Catalog;

namespace PromoCodeBot.Game8;

public sealed class Game8PageParser
{
    private const RegexOptions HeadingOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string LivestreamHeading = @"\AVersion [0-9]+(?:\.[0-9]+)* Livestream Codes\z";
    private const string ZzzCodeHeader = @"\A(?:[0-9]+(?:\.[0-9]+)* )?Code\z";
    private const string PetitPlanetCodeHeader = @"\ARedeem Codes\z";

    /// <summary>Извлекает действующие и трансляционные коды из ожидаемой структуры статьи Game8.</summary>
    /// <remarks>При изменении разметки или неоднозначных данных парсер завершает разбор ошибкой, чтобы не сохранить неполный каталог.</remarks>
    public PromoCodeSnapshot Parse(string html, PromoCodePair pair)
    {
        var petitPlanet = pair.Id == PromoCodePair.PetitPlanetGame8.Id;
        if (!petitPlanet && pair.Id != PromoCodePair.ZenlessZoneZeroGame8.Id)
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

        var blocks = articles[0].QuerySelectorAll("h1, h2, h3, h4, table, p.a-paragraph")
            .Where(block => block.ParentElement?.Closest("table") is null)
            .ToArray();

        var endOfCodeChapters = Array.FindIndex(blocks, block =>
            block.LocalName == "h2" &&
            Regex.IsMatch(ReadText(block), @"\b(?:How to Redeem|Expired)\b", HeadingOptions));
        var codeChapters = endOfCodeChapters < 0 ? blocks : blocks[..endOfCodeChapters];
        var activeHeading = FindHeading(codeChapters, "h2",
            petitPlanet ? @"\APetit Planet(?: [0-9]+(?:\.[0-9]+)*)? Codes\z" : @"\AActive Zenless Zone Zero Codes?\b", "active codes");
        var activeChapterEnd = FindBoundary(blocks, activeHeading, "h1", "h2");
        if (petitPlanet && activeChapterEnd == blocks.Length)
        {
            throw new InvalidDataException("Game8 HTML ends before the active chapter boundary.");
        }

        var activeChapter = blocks[(activeHeading + 1)..activeChapterEnd];
        var activeStart = FindHeading(activeChapter, "h3",
            petitPlanet ? @"\AAll Active Redeem Codes\z" : @"\AAll ZZZ Codes for\b", "all active codes");
        var activeEnd = FindBoundary(activeChapter, activeStart, petitPlanet ? ["h3", "h4"] : ["h3"]);
        var active = activeChapter[(activeStart + 1)..activeEnd];

        var (activeCodes, activeNotes) = ReadSection(active, PromoCodeSection.Active, pair.SourceUrl, petitPlanet);
        var livestreamCodes = ReadLivestream(blocks, codeChapters, active, pair.SourceUrl, petitPlanet);
        var alternativeNote = activeNotes.FirstOrDefault(note => ReadText(note).Contains("alternative codes", StringComparison.OrdinalIgnoreCase));

        // Код может встречаться в обеих секциях: объединяем записи по ключу, не теряя награды и метаданные.
        var codes = new Dictionary<string, PromoCode>(StringComparer.OrdinalIgnoreCase);
        foreach (var code in activeCodes.Concat(livestreamCodes))
        {
            codes[code.Key] = codes.TryGetValue(code.Key, out var previous) ? Merge(previous, code) : code;
        }

        return new PromoCodeSnapshot(codes.Values.ToArray(), alternativeNote is null ? null : ReadText(alternativeNote));
    }

    private static IEnumerable<PromoCode> ReadLivestream(
        IElement[] blocks, IElement[] codeChapters, IElement[] activeSection, Uri articleUrl, bool petitPlanet)
    {
        var start = FindHeading(codeChapters, "h3", LivestreamHeading, "livestream codes", required: !petitPlanet);
        if (start < 0)
        {
            // У Petit Planet секция может отсутствовать. Таблица кодов за пределами
            // распознанной секции означает, что страница пришла в другом формате.
            if (codeChapters.Except(activeSection).Any(block => block.LocalName == "table" && IsCodeTable(block)))
            {
                throw new InvalidDataException("Game8 has a codes table outside the recognized active section without a livestream heading.");
            }

            return [];
        }

        if (FindBoundary(blocks, start, "h1", "h2") == blocks.Length)
        {
            throw new InvalidDataException("Game8 HTML ends before the livestream chapter boundary.");
        }

        var end = FindBoundary(blocks, start, petitPlanet ? ["h1", "h2", "h3", "h4"] : ["h1", "h2", "h3"]);
        var (codes, notes) = ReadSection(blocks[(start + 1)..end], PromoCodeSection.Livestream, articleUrl, petitPlanet);
        return codes.Select(code => Game8LivestreamNotes.Apply(code, notes));
    }

    private static bool IsCodeTable(IElement table)
    {
        var headers = table.QuerySelector("tr")?.Children.Select(ReadText).ToArray() ?? [];
        return table.QuerySelector("input.a-clipboard__textInput") is not null ||
            (headers.Contains("Rewards", StringComparer.OrdinalIgnoreCase) && headers.Any(text =>
                Regex.IsMatch(text, ZzzCodeHeader, HeadingOptions) || Regex.IsMatch(text, PetitPlanetCodeHeader, HeadingOptions)));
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
        block.LocalName == tag && Regex.IsMatch(ReadText(block), pattern, HeadingOptions);

    private static int FindBoundary(IElement[] blocks, int start, params string[] headings)
    {
        var boundary = Array.FindIndex(blocks, start + 1, block => headings.Contains(block.LocalName));
        return boundary < 0 ? blocks.Length : boundary;
    }

    private static (PromoCode[] Codes, IElement[] Notes) ReadSection(
        IElement[] blocks, PromoCodeSection section, Uri articleUrl, bool petitPlanet)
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
        var codePattern = petitPlanet && section == PromoCodeSection.Active ? PetitPlanetCodeHeader : ZzzCodeHeader;
        var codeColumn = Array.FindIndex(headers, text => Regex.IsMatch(text, codePattern, HeadingOptions) ||
            (petitPlanet && section == PromoCodeSection.Livestream && Regex.IsMatch(text, PetitPlanetCodeHeader, HeadingOptions)));
        var rewardsColumn = Array.FindIndex(headers, text => text.Equals("Rewards", StringComparison.OrdinalIgnoreCase));
        if (headers.Length != 2 || codeColumn < 0 || rewardsColumn < 0 ||
            rows[0].Children.Any(cell => cell.LocalName != "th" || HasSpans(cell)))
        {
            var codeHeader = petitPlanet && section == PromoCodeSection.Active ? "Redeem Codes" : "Code";
            throw new InvalidDataException($"Game8 {section} table must have {codeHeader} and Rewards columns.");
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

                codes.Add(ReadRow(cells[codeColumn], cells[rewardsColumn], section, articleUrl, petitPlanet));
            }
            catch (InvalidDataException exception)
            {
                throw new InvalidDataException($"Game8 {section} table row {index}: {exception.Message}", exception);
            }
        }

        return (codes.ToArray(), blocks[(tableIndex + 1)..].Where(block => block.LocalName == "p").ToArray());
    }

    private static bool HasSpans(IElement cell) => cell.HasAttribute("colspan") || cell.HasAttribute("rowspan");

    private static PromoCode ReadRow(IElement codeCell, IElement rewardsCell, PromoCodeSection section, Uri articleUrl, bool petitPlanet)
    {
        var inputs = codeCell.QuerySelectorAll("input.a-clipboard__textInput");
        var code = inputs.Length == 1 ? NormalizeSpace(inputs[0].GetAttribute("value") ?? "") : "";
        if (!Regex.IsMatch(code, @"\A[A-Za-z0-9]+\z"))
        {
            throw new InvalidDataException("Expected one clipboard input with an alphanumeric code.");
        }

        var widget = codeCell.Children.First(child => child == inputs[0] || child.Contains(inputs[0]));
        if (rewardsCell.Children.Length == 0 || rewardsCell.ChildNodes.OfType<IText>().Any(text => !string.IsNullOrWhiteSpace(text.TextContent)) ||
            rewardsCell.Children.Any(element => !element.Matches("div.align")))
        {
            throw new InvalidDataException($"Unrecognized rewards for {code}.");
        }

        var rewards = rewardsCell.Children
            .Select(reward => petitPlanet ? ReadPetitPlanetReward(reward, articleUrl) : ReadReward(reward, articleUrl)).ToArray();
        return new PromoCode(code, code.ToUpperInvariant(), petitPlanet ? null : ReadRegion(codeCell, widget),
            rewards, section, Note: null, ExpiresAt: null, DeclaredExpired: false)
        {
            SourceDateAdded = petitPlanet ? ReadDateAdded(codeCell, widget) : null
        };
    }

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

    private static string? ReadDateAdded(IElement codeCell, IElement widget)
    {
        var text = NormalizeSpace(string.Join(" ", codeCell.ChildNodes
            .Where(node => node != widget && node is not IElement { LocalName: "a" })
            .Select(node => node.TextContent)));
        var labels = Regex.Matches(text, @"\bDate Added\b", HeadingOptions);
        if (labels.Count == 0)
        {
            return null;
        }

        var label = labels[0];
        var dateText = Regex.Replace(text[(label.Index + label.Length)..], @"\s*\(NEW\)\s*\z", "", HeadingOptions);
        var date = Regex.Match(dateText, @"\A\s*:\s*([0-9]{1,2})/([0-9]{1,2})\s*\z");
        if (labels.Count != 1 || !date.Success ||
            !DateOnly.TryParseExact($"2000-{date.Groups[1].Value}-{date.Groups[2].Value}", "yyyy-M-d",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var monthDay))
        {
            throw new InvalidDataException("Expected one valid month/day next to Date Added.");
        }

        return monthDay.ToString("MM-dd", CultureInfo.InvariantCulture);
    }

    private static PromoCodeReward ReadPetitPlanetReward(IElement reward, Uri articleUrl)
    {
        var images = reward.QuerySelectorAll("img");
        var links = reward.QuerySelectorAll("a[href]");
        var match = Regex.Match(ReadText(reward), @"\A(.+)[x×]\s*([0-9]{1,3}(?:,[0-9]{3})+|[0-9]+)\z", HeadingOptions);
        if (images.Length != 1 || links.Length > 1 || !match.Success || string.IsNullOrWhiteSpace(match.Groups[1].Value) ||
            !long.TryParse(match.Groups[2].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var quantity) || quantity <= 0)
        {
            throw new InvalidDataException("Expected one reward image, a visible name and a positive quantity.");
        }

        return new PromoCodeReward(match.Groups[1].Value.TrimEnd(), quantity,
            ReadWebUrl(articleUrl, links.FirstOrDefault()?.GetAttribute("href")),
            ReadWebUrl(articleUrl, images[0].GetAttribute("data-src")));
    }

    private static PromoCodeReward ReadReward(IElement reward, Uri articleUrl)
    {
        if (reward.Children.Length != 1 || !reward.Children[0].Matches("a[href]") ||
            reward.ChildNodes.TakeWhile(node => node != reward.Children[0])
                .OfType<IText>().Any(text => !string.IsNullOrWhiteSpace(text.TextContent)))
        {
            throw new InvalidDataException("Expected one link for each reward.");
        }

        var link = reward.Children[0];
        var image = link.QuerySelector("img");
        var name = ReadText(link);
        if (name.Length == 0)
        {
            name = NormalizeSpace(image?.GetAttribute("alt") ?? "");
        }

        var amount = NormalizeSpace(string.Concat(reward.ChildNodes.SkipWhile(node => node != link).Skip(1)
            .OfType<IText>().Select(node => node.TextContent)));
        var match = Regex.Match(amount, @"\A[x×]\s*([0-9]{1,3}(?:,[0-9]{3})+|[0-9]+)\z", HeadingOptions);
        if (name.Length == 0 || !match.Success ||
            !long.TryParse(match.Groups[1].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var quantity) || quantity <= 0)
        {
            throw new InvalidDataException("Expected a reward name and a positive quantity after the link.");
        }

        return new PromoCodeReward(name, quantity, ReadWebUrl(articleUrl, link.GetAttribute("href")),
            ReadWebUrl(articleUrl, image?.GetAttribute("data-src")));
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
            rewards.Add(reward with { Url = reward.Url ?? match.Url, ImageUrl = reward.ImageUrl ?? match.ImageUrl });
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
