using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using PromoCodeBot.Game8;

namespace PromoCodeBot.Catalog;

internal sealed class FallbackSource(Game8PageClient client)
{
    public static PromoCodePair? For(PromoCodePair pair)
    {
        if (pair.SourceId != "game8")
        {
            return null;
        }

        var path = pair.Game switch
        {
            GameId.ZenlessZoneZero => "zenless",
            GameId.HonkaiStarRail => "star-rail",
            GameId.GenshinImpact => "genshin-impact",
            _ => null
        };
        if (path is not null)
        {
            return pair with { SourceId = "prydwen", SourceName = "Prydwen", SourceUrl = new($"https://www.prydwen.gg/{path}/codes") };
        }

        return pair.Game == GameId.PetitPlanet
            ? pair with { SourceId = "petithub", SourceName = "PetitHub", SourceUrl = new("https://petithub.ru/promocodes/") }
            : null;
    }

    public async Task<PromoCodeSnapshot> ReadSnapshotAsync(PromoCodePair fallback, CancellationToken token) =>
        Parse(await client.GetHtmlAsync(fallback, token), fallback);

    internal static PromoCodeSnapshot Parse(string html, PromoCodePair fallback)
    {
        using var document = new HtmlParser().ParseDocument(html);
        var canonical = document.QuerySelector("link[rel=canonical]")?.GetAttribute("href");
        if (canonical?.TrimEnd('/') != fallback.SourceUrl.AbsoluteUri.TrimEnd('/'))
        {
            throw new InvalidDataException("Unexpected fallback article.");
        }

        var petit = fallback.Game == GameId.PetitPlanet;
        var list = document.QuerySelectorAll(petit ? ".promo-group:not(.expired-group)" : "#active-code-list");
        if (list.Length != 1 || (petit && list[0].QuerySelector(".group-title")?.TextContent.Trim() != "Активные"))
        {
            throw new InvalidDataException("Missing or ambiguous active code list.");
        }

        var cards = document.QuerySelectorAll(petit
            ? ".promo-group:not(.expired-group) .promo-card"
            : "#active-code-list .code-card, #program-code-list .code-card");
        var codes = new List<PromoCode>();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var archived = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in document.QuerySelectorAll(petit ? ".expired-group .promo-card" : "#expired-code-list .code-card"))
        {
            ReadArchivedCard(card);
        }
        var budget = new CatalogBudget(fallback.SourceName);
        foreach (var card in cards)
        {
            if (!petit)
            {
                if (card.ClassList.Contains("is-expired") || card.GetAttribute("data-state") == "expired" ||
                    card.GetAttribute("data-manually-expired") == "true")
                {
                    ReadArchivedCard(card);
                    continue;
                }
                if (card.GetAttribute("data-state") != "active" || card.GetAttribute("data-manually-expired") != "false")
                {
                    throw new InvalidDataException("Unknown Prydwen code state.");
                }
            }

            var code = ReadCode(card);
            if (code is null || !keys.Add(code))
            {
                throw new InvalidDataException("Invalid or duplicate fallback code.");
            }

            var expiry = card.GetAttribute(petit ? "data-expiry" : "data-expires-at");
            DateTimeOffset? expiresAt = null;
            if (expiry != "")
            {
                if (expiry is null || (!expiry.EndsWith('Z') && expiry.Length != 25) ||
                    !DateTimeOffset.TryParseExact(expiry, "yyyy-MM-dd'T'HH:mm:ssK", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date))
                {
                    throw new InvalidDataException("Invalid fallback expiry.");
                }
                expiresAt = date;
            }

            var rewards = card.QuerySelectorAll(petit ? ".promo-reward > span" : ".code-reward")
                .Select(element => ReadReward(element.TextContent.Trim(), petit)).ToArray();
            if (rewards.Length == 0)
            {
                throw new InvalidDataException("Missing fallback rewards.");
            }
            var section = card.GetAttribute("data-code-group") == "program"
                ? PromoCodeSection.Livestream : PromoCodeSection.Active;
            var entry = new PromoCode(code, code.ToUpperInvariant(), null, rewards, section,
                $"Источник: {fallback.SourceName}", expiresAt, false);
            budget.Add(entry, codes.Count + 1);
            codes.Add(entry);
        }

        archived.ExceptWith(keys);
        return codes.Count == 0
            ? throw new InvalidDataException("Empty fallback code list.")
            : new PromoCodeSnapshot(codes, null) { ArchivedKeys = archived };

        void ReadArchivedCard(IElement card)
        {
            if (ReadCode(card) is { } value)
            {
                archived.Add(value.ToUpperInvariant());
            }
        }

        string? ReadCode(IElement card)
        {
            var value = card.QuerySelector(petit ? ".promo-code" : ".code-card-heading code")?.TextContent.Trim();
            return value is { Length: > 0 and <= 128 } && value.All(char.IsAsciiLetterOrDigit) &&
                (petit || value == card.GetAttribute("data-code")) ? value : null;
        }
    }

    private static PromoCodeReward ReadReward(string text, bool petit)
    {
        var match = Regex.Match(text, petit
            ? @"\A[хx×]\s*(?<count>[0-9]+)\s+(?<name>.+)\z"
            : @"\A(?<name>.+?)\s*×\s*(?<count>[0-9]+(?:,[0-9]{3})*)\z", RegexOptions.NonBacktracking);
        var name = match.Groups["name"].Value.Trim().Replace('’', '\'');
        if (name.Length is 0 or > 160 || !long.TryParse(match.Groups["count"].Value,
                NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var count) || count <= 0)
        {
            throw new InvalidDataException("Invalid fallback reward.");
        }
        return new PromoCodeReward(name, count, null);
    }
}
