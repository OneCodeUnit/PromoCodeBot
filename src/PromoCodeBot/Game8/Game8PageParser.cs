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
        return BuildSnapshot(activeCodes.Concat(livestreamCodes), alternativeNote is null ? null : ReadText(alternativeNote));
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

    private static (PromoCode[] Codes, IElement[] Blocks) ReadSpecialProgram(
        IElement[] blocks, IElement[] codeChapters, PromoCodePair pair)
    {
        var genshin = pair.Id == PromoCodePair.GenshinImpactGame8.Id;
        var livestreamHeading = FindHeading(codeChapters, genshin ? "h2" : "h2, h3",
            genshin ? @"\A[0-9]+(?:\.[0-9]+)* Special Program Codes\z" : @"\AHSR [0-9]+(?:\.[0-9]+)* Livestream (?:Redeem )?Codes\z",
            "special program codes", required: false);
        IElement[] streamBlocks = [];
        PromoCode[] streamCodes = [];
        if (livestreamHeading >= 0)
        {
            var chapter = ReadChapter(blocks, livestreamHeading);
            if (genshin)
            {
                var global = FindHeading(chapter, "h4", @"\AGlobal-Exclusive Codes\z", "global special program codes");
                streamBlocks = chapter[(global + 1)..FindBoundary(chapter, global, "h3", "h4")];
                (streamCodes, _) = ReadSection(streamBlocks, PromoCodeSection.Livestream, pair, GlobalCodesHeader);
            }
            else
            {
                chapter = blocks[(livestreamHeading + 1)..FindBoundary(blocks, livestreamHeading, "h1", "h2", "h3", "h4")];
                streamCodes = ReadStarRailLivestreamList(chapter, pair);
            }

            var (note, deadline) = Game8LivestreamNotes.ReadSharedDeadline(chapter);
            if (streamCodes.Any(code => code.ExpiresAt is { } expiry && expiry != deadline))
            {
                throw new InvalidDataException("Game8 lists contradictory expiry times for special program codes.");
            }

            streamCodes = streamCodes.Select(code => code with { Note = note, ExpiresAt = deadline }).ToArray();
        }

        if (!genshin && codeChapters.Any(block => block.LocalName == "ul" &&
            block.QuerySelectorAll("a[href]").Any(link =>
                ReadWebUrl(pair.SourceUrl, link.GetAttribute("href"))?.Host == pair.GetRedemptionUrl("").Host) &&
            (livestreamHeading < 0 || !blocks[(livestreamHeading + 1)..FindBoundary(blocks, livestreamHeading, "h1", "h2", "h3", "h4")].Contains(block))))
        {
            throw new InvalidDataException("Unrecognized Star Rail redemption list outside the livestream section.");
        }

        return (streamCodes, streamBlocks);
    }

    private static PromoCode[] ReadStarRailLivestreamList(IElement[] blocks, PromoCodePair pair)
    {
        var lists = blocks.Where(block => block.LocalName == "ul").ToArray();
        if (lists.Length != 1 || lists[0].Children.Length == 0)
        {
            throw new InvalidDataException("Game8 must contain one list of Star Rail livestream codes.");
        }

        return lists[0].Children.Select(item =>
        {
            var links = item.Children;
            var code = links.Length > 0 ? ReadText(links[0]) : "";
            if (item.LocalName != "li" || links.Length < 2 || links.Any(link => !link.Matches("a[href]")) ||
                !IsCode(code) || ReadWebUrl(pair.SourceUrl, links[0].GetAttribute("href")) != pair.GetRedemptionUrl(code) ||
                links[0].NextSibling?.TextContent.Trim() != "(")
            {
                throw new InvalidDataException("Expected a Star Rail livestream code link followed by reward links.");
            }

            var rewards = links.Skip(1).Select((link, index) =>
            {
                var suffix = index == links.Length - 2 ? ")" : ",";
                var amount = NormalizeSpace(link.NextSibling?.TextContent ?? "");
                if (!amount.EndsWith(suffix, StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"Unrecognized livestream rewards for {code}.");
                }

                return ReadLinkedReward(link, amount[..^1].TrimEnd(), pair.SourceUrl);
            }).ToArray();
            return new PromoCode(code, code.ToUpperInvariant(), Region: null, rewards, PromoCodeSection.Livestream,
                Note: null, ExpiresAt: null, DeclaredExpired: false);
        }).ToArray();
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

        long size = 0;
        // Код может встречаться в обеих секциях: объединяем записи по ключу, не теряя награды и метаданные.
        var codes = new Dictionary<string, PromoCode>(StringComparer.OrdinalIgnoreCase);
        foreach (var code in entries)
        {
            if (code.Rewards.Count > 50 || code.Rewards.Any(reward => reward.Name.Length > 256) ||
                code.Note?.Length > 8192 || code.Region?.Length > 256)
            {
                throw new InvalidDataException("Game8 reward or note exceeds the limit.");
            }

            size += code.Code.Length + (code.Region?.Length ?? 0) + (code.Note?.Length ?? 0) +
                code.Rewards.Sum(reward => reward.Name.Length + 32);
            if (size > 128 * 1024 || (codes.Count >= 500 && !codes.ContainsKey(code.Key)))
            {
                throw new InvalidDataException("Game8 catalog exceeds the delivery budget.");
            }

            codes[code.Key] = codes.TryGetValue(code.Key, out var previous) ? Merge(previous, code) : code;
        }

        return new PromoCodeSnapshot(codes.Values.ToArray(), alternativeNote);
    }

    private static (PromoCode[] Codes, IElement[] Blocks) ReadLivestream(
        IElement[] blocks, IElement[] codeChapters, PromoCodePair pair)
    {
        var petitPlanet = pair.Id == PromoCodePair.PetitPlanetGame8.Id;
        var start = FindHeading(codeChapters, "h3", LivestreamHeading, "livestream codes", required: !petitPlanet);
        if (start < 0)
        {
            return ([], []);
        }

        if (FindBoundary(blocks, start, "h1", "h2") == blocks.Length)
        {
            throw new InvalidDataException("Game8 HTML ends before the livestream chapter boundary.");
        }

        var end = FindBoundary(blocks, start, petitPlanet ? ["h1", "h2", "h3", "h4"] : ["h1", "h2", "h3"]);
        var section = blocks[(start + 1)..end];
        var (codes, notes) = ReadSection(section, PromoCodeSection.Livestream, pair,
            petitPlanet ? $"{ZzzCodeHeader}|{RedeemCodesHeader}" : ZzzCodeHeader);
        return (codes.Select(code => Game8LivestreamNotes.Apply(code, notes)).ToArray(), section);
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

    private static (PromoCode[] Codes, IElement[] Notes) ReadSection(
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

    private static PromoCodeReward ReadPetitPlanetReward(IElement reward, Uri articleUrl)
    {
        var images = reward.QuerySelectorAll("img");
        var links = reward.QuerySelectorAll("a");
        var match = Regex.Match(ReadText(reward), @"\A(.+)[x×]\s*([0-9]{1,3}(?:,[0-9]{3})+|[0-9]+)\z", HeadingOptions);
        if (images.Length != 1 || links.Length > 1 || !match.Success || string.IsNullOrWhiteSpace(match.Groups[1].Value) ||
            !long.TryParse(match.Groups[2].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var quantity) || quantity <= 0)
        {
            throw new InvalidDataException("Expected one reward image, a visible name and a positive quantity.");
        }

        return new PromoCodeReward(match.Groups[1].Value.TrimEnd(), quantity,
            ReadWebUrl(articleUrl, images[0].GetAttribute("data-src")));
    }

    private static PromoCodeReward ReadReward(IElement reward, Uri articleUrl)
    {
        if (reward.Children.Length != 1 || !reward.Children[0].Matches("a") ||
            reward.ChildNodes.TakeWhile(node => node != reward.Children[0])
                .OfType<IText>().Any(text => !string.IsNullOrWhiteSpace(text.TextContent)))
        {
            throw new InvalidDataException("Expected one link for each reward.");
        }

        var link = reward.Children[0];
        var amount = NormalizeSpace(string.Concat(reward.ChildNodes.SkipWhile(node => node != link).Skip(1)
            .OfType<IText>().Select(node => node.TextContent)));
        return ReadLinkedReward(link, amount, articleUrl);
    }

    private static PromoCodeReward ReadLinkedReward(IElement link, string amount, Uri articleUrl)
    {
        var image = link.QuerySelector("img");
        var name = ReadText(link);
        if (name.Length == 0)
        {
            name = NormalizeSpace(image?.GetAttribute("alt") ?? "");
        }

        var match = Regex.Match(amount, @"\A[x×]\s*([0-9]{1,3}(?:,[0-9]{3})+|[0-9]+)\z", HeadingOptions);
        if (name.Length == 0 || !match.Success ||
            !long.TryParse(match.Groups[1].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var quantity) || quantity <= 0)
        {
            throw new InvalidDataException("Expected a reward name and a positive quantity after the link.");
        }

        return new PromoCodeReward(name, quantity, ReadWebUrl(articleUrl, image?.GetAttribute("data-src")));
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
