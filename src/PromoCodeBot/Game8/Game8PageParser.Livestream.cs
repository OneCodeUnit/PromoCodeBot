using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using PromoCodeBot.Catalog;

namespace PromoCodeBot.Game8;

public sealed partial class Game8PageParser
{    private static (PromoCode[] Codes, IElement[] Blocks) ReadSpecialProgram(
        IElement[] blocks, IElement[] codeChapters, PromoCodePair pair)
    {
        var genshin = pair.Id == PromoCodePair.GenshinImpactGame8.Id;
        var livestreamHeading = FindHeading(codeChapters, genshin ? "h2" : "h2, h3",
            genshin ? @"\A[0-9]+(?:\.[0-9]+)* Special Program Codes\z" : @"\AHSR [0-9]+(?:\.[0-9]+)* Livestream (?:Redeem )?Codes\z",
            "special program codes", required: false);
        IElement[] streamBlocks = [];
        PromoCode[] streamCodes = [];
        if (!genshin && livestreamHeading >= 0 && livestreamHeading + 1 < codeChapters.Length &&
            codeChapters[livestreamHeading].LocalName == "h2" &&
            IsHeading(codeChapters[livestreamHeading + 1], "h3", @"\AAll [0-9]+(?:\.[0-9]+)* Livestream Redeem Codes\z"))
        {
            livestreamHeading++;
        }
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
}
