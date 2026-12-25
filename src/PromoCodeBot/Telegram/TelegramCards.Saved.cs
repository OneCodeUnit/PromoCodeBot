using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using PromoCodeBot.Catalog;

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
                var prefix = html[..match.Index];
                var start = prefix.LastIndexOf("<code>", StringComparison.Ordinal);
                if (start < 0 || !prefix.EndsWith("</code> &#183; ", StringComparison.Ordinal))
                {
                    return label;
                }
                code = prefix[(start + 6)..^"</code> &#183; ".Length];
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
