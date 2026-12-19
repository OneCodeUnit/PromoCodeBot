using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using PromoCodeBot.Catalog;
using PromoCodeBot.Storage;

namespace PromoCodeBot.Telegram;

internal static class TelegramCards
{
    private const int MessageLimit = 4096;
    internal const int HtmlByteLimit = 32 * 1024;
    // У каждой строки карточки не более одной ссылки. Этот предел оставляет место
    // для заголовка, тега и кодированного текста даже на строке в 4096 символов.
    private const int LinkByteLimit = 2048;
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
    private static readonly Dictionary<string, (string Name, string Emoji)> ZzzRewards = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Polychrome"] = ("Полихромы", "🌈"),
        ["Denny"] = ("Денни", "🪙"),
        ["Official Investigator Log"] = ("Журнал специалиста", "📘"),
        ["Senior Investigator Log"] = ("Журнал эксперта", "📕"),
        ["W-Engine Energy Module"] = ("Энергомодуль амплификатора", "🔋"),
        ["W-Engine Power Supply"] = ("Источник питания амплификатора", "🔌"),
        ["Concentrated Cooling Fluid"] = ("Концентрированный хладагент", "🧊"),
        ["Energy Transfer Fluid"] = ("Жидкий проводник", "💧"),
        ["Bangboo System Widget"] = ("Виджет системы банбу", "🤖"),
        ["Bangboo Algorithm Module"] = ("Алгоритмический модуль банбу", "💾"),
        ["Ether Plating Agent"] = ("Эфирное покрытие", "✨"),
        ["Crystallized Plating Agent"] = ("Кристаллическое покрытие", "💎")
    };
    private static readonly Dictionary<string, (string Name, string Emoji)> GenshinRewards = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Primogem"] = ("Камень Истока", "🌟"),
        ["Mora"] = ("Мора", "🪙"),
        ["Fine Enhancement Ore"] = ("Превосходная руда усиления", "⛏️"),
        ["Mystic Enhancement Ore"] = ("Волшебная руда усиления", "💎"),
        ["Adventurer's Experience"] = ("Опыт искателя приключений", "📘"),
        ["Hero's Wit"] = ("Опыт героя", "📕"),
        ["Geode of Replication"] = ("Жеода воссоздания", "🔮")
    };
    private static readonly Dictionary<string, (string Name, string Emoji)> StarRailRewards = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Stellar Jade"] = ("Звёздный нефрит", "💎"),
        ["Stellar Jades"] = ("Звёздный нефрит", "💎"),
        ["Fuel"] = ("Топливо", "⛽"),
        ["Refined Aether"] = ("Очищенный эфир", "🧪"),
        ["Traveler's Guide"] = ("Путеводитель путешественника", "📖"),
        ["Credit"] = ("Кредиты", "🪙"),
        ["Credits"] = ("Кредиты", "🪙")
    };
    private static readonly Dictionary<string, (string Name, string Emoji)> PetitPlanetRewards = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Quartz"] = ("Кварц", "💎"),
        ["Dough"] = ("Монетка", "🪙"),
        ["Broken Seashell"] = ("Ракушка", "🐚"),
        ["Broken Wood"] = ("Щепка", "🪓"),
        ["Stone"] = ("Камень", "🪨"),
        ["Iron Ore"] = ("Железная жеода", "⛏️"),
        ["Raw Timber"] = ("Бревно", "🪵"),
        ["Flamewood"] = ("Огнедерево", "🔥"),
        ["Sea Whistle"] = ("Морской рожок", "📯"),
        ["Lucasprout"] = ("Росток Луки", "🌱"),
        ["Curio Sea Whistle"] = ("Чудесный морской рожок", "🎺")
    };

    /// <summary>Формирует HTML-карточки каталога и разбивает их по ограничению Telegram на длину сообщения.</summary>
    public static IReadOnlyList<string> Render(string heading, PromoCodePair pair, SubscriptionFormat format,
        IReadOnlyList<PromoCode> active, IReadOnlyList<PromoCode>? expired = null, string? note = null)
    {
        var ended = expired ?? [];
        var blocks = new List<IReadOnlyList<Part[]>> { new Part[][] { [new(heading, "b")] } };
        if (active.Count == 0)
        {
            blocks.Add(new Part[][] { [new("Действующих кодов нет.")] });
        }

        blocks.AddRange(active.Select(code => CodeBlock(pair, format, code, expired: false)));
        if (!string.IsNullOrWhiteSpace(note))
        {
            blocks.Add(new Part[][] { [new(note)] });
        }

        if (ended.Count > 0)
        {
            var first = CodeBlock(pair, format, ended[0], expired: true);
            first.Insert(0, [new("Истекли", "b")]);
            blocks.Add(first);
            blocks.AddRange(ended.Skip(1).Select(code => CodeBlock(pair, format, code, expired: true)));
        }

        var cards = new List<string>();
        var buffer = new StringBuilder();
        var length = 0;
        var htmlBytes = 0;
        foreach (var block in blocks)
        {
            var lines = block.SelectMany(line => RenderLine(line, MessageLimit)).ToArray();
            var wholeBlock = JoinLines(lines);
            if (wholeBlock.Length <= MessageLimit && wholeBlock.HtmlBytes <= HtmlByteLimit)
            {
                Append(wholeBlock, "\n\n");
                continue;
            }

            var separator = "\n\n";
            foreach (var line in lines)
            {
                Append(line, separator);
                separator = "\n";
            }
        }

        if (length > 0)
        {
            cards.Add(buffer.ToString());
        }

        return cards;

        void Append(Rendered content, string separator)
        {
            if (length > 0 && (length + separator.Length + content.Length > MessageLimit ||
                htmlBytes + separator.Length + content.HtmlBytes > HtmlByteLimit))
            {
                cards.Add(buffer.ToString());
                buffer.Clear();
                length = 0;
                htmlBytes = 0;
            }

            if (length > 0)
            {
                buffer.Append(separator);
                length += separator.Length;
                htmlBytes += separator.Length;
            }

            buffer.Append(content.Html);
            length += content.Length;
            htmlBytes += content.HtmlBytes;
        }
    }

    public static string Escape(string value) => WebUtility.HtmlEncode(value);

    public static DeliveryDraft Plan(PromoCodePair pair, DeliveryKind kind, IReadOnlyList<DeliveryItem> items)
    {
        // План хранит обе версии каждого фрагмента, чтобы формат подписки можно было применить при отправке.
        var title = $"{pair.GameName} × {pair.SourceName} — {(kind == DeliveryKind.Welcome ? "действующие коды" : "новые коды")}";
        var heading = $"<b>{Escape(title)}</b>";
        var limit = MessageLimit - title.Length - 2;
        var byteLimit = HtmlByteLimit - Encoding.UTF8.GetByteCount(heading) - 2;
        if (limit < 2)
        {
            throw new InvalidDataException("Telegram delivery heading exceeds the message limit.");
        }

        var pages = new List<DeliveryFragment[]>();
        var page = new List<DeliveryFragment>();
        var length = 0;
        var textBytes = 0;
        var linkBytes = 0;
        foreach (var item in items)
        {
            var text = CodeBlock(pair, SubscriptionFormat.Text, item.Code, expired: false)
                .SelectMany(line => RenderLine(line, limit)).ToArray();
            var link = CodeBlock(pair, SubscriptionFormat.Link, item.Code, expired: false)
                .SelectMany(line => RenderLine(line, limit)).ToArray();
            var wholeText = JoinLines(text);
            var wholeLink = JoinLines(link);
            if (wholeText.Length <= limit && wholeText.HtmlBytes <= byteLimit && wholeLink.HtmlBytes <= byteLimit)
            {
                Add(item.Identity, wholeText, wholeLink);
                continue;
            }

            for (var index = 0; index < text.Length; index++)
            {
                Add(item.Identity, text[index], link[index]);
            }
        }

        if (page.Count > 0)
        {
            pages.Add(page.ToArray());
        }

        return new DeliveryDraft(heading, pages.ToArray());

        void Add(DeliveryCode identity, Rendered text, Rendered link)
        {
            if (length > 0 && (length + 2 + text.Length > limit ||
                textBytes + 2 + text.HtmlBytes > byteLimit || linkBytes + 2 + link.HtmlBytes > byteLimit))
            {
                pages.Add(page.ToArray());
                page.Clear();
                length = 0;
                textBytes = 0;
                linkBytes = 0;
            }

            if (length > 0)
            {
                length += 2;
                textBytes += 2;
                linkBytes += 2;
            }

            page.Add(new DeliveryFragment(identity, text.Html, link.Html));
            length += text.Length;
            textBytes += text.HtmlBytes;
            linkBytes += link.HtmlBytes;
        }
    }

    private static List<Part[]> CodeBlock(PromoCodePair pair, SubscriptionFormat format, PromoCode code, bool expired)
    {
        var codePart = !expired && format == SubscriptionFormat.Link && RedemptionLink(pair, code.Code) is { } link
            ? new Part(code.Code, Link: link)
            : new Part(code.Code, "code");
        var result = new List<Part[]> { code.Region is { Length: > 0 } region ? [codePart, new($" {region}")] : [codePart] };
        if (code.SourceDateAdded is { } dateAdded &&
            DateOnly.TryParseExact($"2000-{dateAdded}", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            result.Add([new($"Добавлен на {pair.SourceName} {date.ToString("d MMMM", Russian)}")]);
        }

        var rewardLabels = GetRewardLabels(pair);
        foreach (var reward in code.Rewards)
        {
            var (name, emoji) = rewardLabels is not null && rewardLabels.TryGetValue(reward.Name, out var localized)
                ? localized : (reward.Name, "🎁");
            var linkToReward = IsRewardUrl(pair, reward.Url) ? reward.Url : null;
            result.Add([new($"{emoji} "), new((reward with { Name = name }).DisplayText, Link: linkToReward)]);
        }
        if (!string.IsNullOrWhiteSpace(code.Note))
        {
            result.Add([new(code.Note)]);
        }

        return result;
    }

    private static Dictionary<string, (string Name, string Emoji)>? GetRewardLabels(PromoCodePair pair)
    {
        if (pair.GameName == PromoCodePair.ZenlessZoneZeroGame8.GameName)
        {
            return ZzzRewards;
        }

        if (pair.GameName == PromoCodePair.GenshinImpactGame8.GameName)
        {
            return GenshinRewards;
        }

        if (pair.GameName == PromoCodePair.HonkaiStarRailGame8.GameName)
        {
            return StarRailRewards;
        }

        return pair.GameName == PromoCodePair.PetitPlanetGame8.GameName ? PetitPlanetRewards : null;
    }

    private static bool IsRewardUrl(PromoCodePair pair, Uri? uri) =>
        pair.GameName != PromoCodePair.ZenlessZoneZeroGame8.GameName &&
        pair.GameName != PromoCodePair.PetitPlanetGame8.GameName &&
        pair.GameName != PromoCodePair.GenshinImpactGame8.GameName &&
        pair.GameName != PromoCodePair.HonkaiStarRailGame8.GameName &&
        uri is { IsAbsoluteUri: true, Scheme: "https", UserInfo.Length: 0, IsDefaultPort: true } &&
        uri.IdnHost.Equals(pair.SourceUrl.IdnHost, StringComparison.OrdinalIgnoreCase) && FitsLink(uri);

    private static Uri? RedemptionLink(PromoCodePair pair, string code)
    {
        var url = code.Length <= LinkByteLimit ? pair.GetRedemptionUrl(code) : null;
        return url is not null && FitsLink(url) ? url : null;
    }

    private static bool FitsLink(Uri uri) => uri.AbsoluteUri.Length <= LinkByteLimit &&
        Encoding.UTF8.GetByteCount(Escape(uri.AbsoluteUri)) <= LinkByteLimit;

    // Saved plans can contain anchors rendered before reward hosts were restricted.
    private static readonly Regex SavedAnchor = new(
        """<a href="([^"]*)">([^<]*)</a>""", RegexOptions.NonBacktracking);
    private static readonly Regex SavedFormatting = new(@"</?(?:b|code)>", RegexOptions.NonBacktracking);
    // У старых карточек английская строка награды начинается с одного из этих эмодзи.
    private static readonly Regex SavedReward = new(
        $"^(?:{string.Join("|", new[] { "🌈", "🪙", "📘", "🔋", "🤖", "🎁" }.Select(Escape))}) " +
        "(?<open><a href=\"[^\"]*\">)?(?<name>(?:[A-Za-z '-]|&#39;)+)" +
        $"(?<quantity>{Escape(" ×")}[0-9,]+)(?<close></a>)?$",
        RegexOptions.Multiline | RegexOptions.NonBacktracking);

    /// <summary>Применяет правила отображения к сохранённым частям рассылки.</summary>
    public static string PrepareSavedHtml(PromoCodePair pair, string html)
    {
        var filtered = SavedAnchor.Replace(html, match =>
        {
            var href = WebUtility.HtmlDecode(match.Groups[1].Value);
            var label = match.Groups[2].Value;
            if (Uri.TryCreate(href, UriKind.Absolute, out var url) && IsRewardUrl(pair, url))
            {
                return match.Value;
            }

            var code = WebUtility.HtmlDecode(label);
            if (code.Length == 0 || !code.All(char.IsAsciiLetterOrDigit) || RedemptionLink(pair, code) is not { } link)
            {
                return label;
            }

            // Старые рассылки Genshin содержат английский адрес активации.
            if (pair.Id == PromoCodePair.GenshinImpactGame8.Id && href == $"https://genshin.hoyoverse.com/en/gift?code={code}")
            {
                return $"<a href=\"{Escape(link.AbsoluteUri)}\">{label}</a>";
            }

            return link.AbsoluteUri == href ? match.Value : label;
        });

        var rewardLabels = GetRewardLabels(pair);
        if (rewardLabels is not null)
        {
            var localized = SavedReward.Replace(filtered, match =>
                rewardLabels.TryGetValue(WebUtility.HtmlDecode(match.Groups["name"].Value), out var reward)
                    ? $"{Escape(reward.Emoji)} {match.Groups["open"].Value}{Escape(reward.Name)}{match.Groups["quantity"].Value}{match.Groups["close"].Value}"
                    : match.Value);
            if (localized != filtered && Encoding.UTF8.GetByteCount(localized) <= HtmlByteLimit &&
                WebUtility.HtmlDecode(SavedFormatting.Replace(SavedAnchor.Replace(localized, "$2"), "")).Length <= MessageLimit)
            {
                return localized;
            }
        }

        // У старых планов границы частей уже сохранены. Сохраняем их текст и прогресс,
        // убирая разметку только у части, которая превышает лимит HTML.
        return Encoding.UTF8.GetByteCount(filtered) <= HtmlByteLimit ? filtered :
            SavedFormatting.Replace(SavedAnchor.Replace(filtered, "$2"), "");
    }

    private static IEnumerable<Rendered> RenderLine(Part[] line, int limit)
    {
        var buffer = new StringBuilder();
        var length = 0;
        foreach (var part in line)
        {
            for (var start = 0; start < part.Text.Length;)
            {
                var size = Math.Min(limit - length, part.Text.Length - start);
                if (size > 0 && start + size < part.Text.Length && char.IsHighSurrogate(part.Text[start + size - 1]))
                {
                    size--;
                }

                if (size == 0)
                {
                    yield return new Rendered(buffer.ToString(), length);
                    buffer.Clear();
                    length = 0;
                    continue;
                }

                var text = Escape(part.Text.Substring(start, size));
                buffer.Append(part.Link is { } link ? $"<a href=\"{Escape(link.AbsoluteUri)}\">{text}</a>" :
                    part.Tag is { } tag ? $"<{tag}>{text}</{tag}>" : text);
                length += size;
                start += size;
            }
        }

        if (length > 0)
        {
            yield return new Rendered(buffer.ToString(), length);
        }
    }

    private static Rendered JoinLines(Rendered[] lines) =>
        new(string.Join("\n", lines.Select(line => line.Html)), lines.Sum(line => line.Length) + Math.Max(0, lines.Length - 1));

    private sealed record Part(string Text, string? Tag = null, Uri? Link = null);
    private sealed record Rendered(string Html, int Length)
    {
        public int HtmlBytes { get; } = Encoding.UTF8.GetByteCount(Html);
    }
}
