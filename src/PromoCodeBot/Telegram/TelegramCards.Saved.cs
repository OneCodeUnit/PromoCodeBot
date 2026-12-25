using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using PromoCodeBot.Catalog;
using PromoCodeBot.Storage;

namespace PromoCodeBot.Telegram;

internal static partial class TelegramCards
{
    // У старых планов могут остаться ссылки на награды; сохраняем только ссылки активации кодов.
    private static readonly Regex SavedAnchor = new(
        """<a href="([^"]*)">([^<]*)</a>""", RegexOptions.NonBacktracking);
    private static readonly Regex SavedFormatting = new(@"</?(?:b|code)>", RegexOptions.NonBacktracking);
    // У старых карточек английская строка награды начинается с одного из этих эмодзи.
    private static readonly Regex SavedReward = new(
        $"^(?:{string.Join("|", new[] { "🌈", "🪙", "📘", "🔋", "🤖", "🎁" }.Select(Escape))}) " +
        "(?<name>(?:[A-Za-z '-]|&#39;)+)" +
        $"(?<quantity>{Escape(" ×")}[0-9,]+)$",
        RegexOptions.Multiline | RegexOptions.NonBacktracking);

    // Сохраняем границы исходных частей. Одну часть можно разбить, но нельзя
    // объединять её с соседней: получатели могли подтвердить разное число частей.
    internal static (DeliveryDraft Draft, int[] Positions) UpgradeDraft(PromoGame game, DeliveryDraft old)
    {
        var heading = old.Heading.Replace($" {Escape("×")} Game8", "", StringComparison.Ordinal);
        var positions = new int[old.Parts.Length];
        var pages = new List<DeliveryFragment[]>();
        for (var index = 0; index < old.Parts.Length; index++)
        {
            positions[index] = pages.Count;
            var page = new List<DeliveryFragment>();
            var length = Visible(heading);
            var bytes = Encoding.UTF8.GetByteCount(heading);
            foreach (var fragment in old.Parts[index])
            {
                var html = fragment.Text;
                if (html.StartsWith("<code>", StringComparison.Ordinal) && html.IndexOf("</code>", StringComparison.Ordinal) is > 6 and var end)
                {
                    var code = html[6..end];
                    if (code.Equals(fragment.Identity.Key, StringComparison.OrdinalIgnoreCase) && RedemptionLink(game, code) is { } url)
                    {
                        html = html.Insert(end + 7, $"{Escape(" · ")}<a href=\"{Escape(url.AbsoluteUri)}\">Активировать</a>");
                    }
                }

                if (Visible(heading) + 2 + Visible(html) > MessageLimit ||
                    Encoding.UTF8.GetByteCount(heading) + 2 + Encoding.UTF8.GetByteCount(html) > HtmlByteLimit)
                {
                    // Прежний блок помещался целиком. Выносим строку кода отдельно.
                    var split = html.IndexOf('\n');
                    if (split < 0) throw new InvalidDataException("Oversized legacy fragment.");
                    Append(fragment with { Text = html[..split] });
                    Append(fragment with { Text = html[(split + 1)..] });
                }
                else
                {
                    Append(fragment with { Text = html });
                }
            }
            pages.Add(page.ToArray());

            void Append(DeliveryFragment fragment)
            {
                var size = Visible(fragment.Text) + 2;
                var encoded = Encoding.UTF8.GetByteCount(fragment.Text) + 2;
                if (length + size > MessageLimit || bytes + encoded > HtmlByteLimit)
                {
                    pages.Add(page.ToArray());
                    page.Clear();
                    length = Visible(heading);
                    bytes = Encoding.UTF8.GetByteCount(heading);
                }
                page.Add(fragment);
                length += size;
                bytes += encoded;
            }
        }

        return (new DeliveryDraft(heading, pages.ToArray()), positions);

        static int Visible(string value) =>
            WebUtility.HtmlDecode(SavedFormatting.Replace(SavedAnchor.Replace(value, "$2"), "")).Length;
    }

    /// <summary>Применяет правила отображения к сохранённым частям рассылки.</summary>
    public static string PrepareSavedHtml(PromoGame pair, string html)
    {
        var filtered = SavedAnchor.Replace(html, match =>
        {
            var href = WebUtility.HtmlDecode(match.Groups[1].Value);
            var label = match.Groups[2].Value;
            var code = WebUtility.HtmlDecode(label);
            if (label == "Активировать")
            {
                var prefix = html.AsSpan(0, match.Index);
                var separator = "</code>" + Escape(" · ");
                var start = prefix.LastIndexOf("<code>", StringComparison.Ordinal);
                if (start < 0 || !prefix.EndsWith(separator, StringComparison.Ordinal))
                {
                    return label;
                }
                code = prefix[(start + 6)..^separator.Length].ToString();
            }
            if (code.Length == 0 || !code.All(char.IsAsciiLetterOrDigit) || RedemptionLink(pair, code) is not { } link)
            {
                return label;
            }

            // Старые рассылки Genshin содержат английский адрес активации.
            if (pair.Game == GameId.GenshinImpact && href == $"https://genshin.hoyoverse.com/en/gift?code={code}")
            {
                return $"<a href=\"{Escape(link.AbsoluteUri)}\">{label}</a>";
            }

            return link.AbsoluteUri == href ? match.Value : label;
        });

        var rewardLabels = RewardLocalization.For(pair.Game);
        if (rewardLabels is not null)
        {
            var localized = SavedReward.Replace(filtered, match =>
                rewardLabels.TryGetValue(WebUtility.HtmlDecode(match.Groups["name"].Value), out var reward)
                    ? $"{Escape(reward.Emoji)} {Escape(reward.Name)}{match.Groups["quantity"].Value}"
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
}
