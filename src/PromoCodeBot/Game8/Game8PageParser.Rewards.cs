using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using PromoCodeBot.Catalog;

namespace PromoCodeBot.Game8;

public sealed partial class Game8PageParser
{    private static PromoCodeReward ReadPetitPlanetReward(IElement reward, Uri articleUrl)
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
}
