using System.Net;
using System.Text;
using PromoCodeBot.Catalog;
using PromoCodeBot.Storage;

namespace PromoCodeBot.Telegram;

internal sealed record TelegramCard(string Html, Uri? PhotoUrl = null);

internal static class TelegramCards
{
    private const int MessageLimit = 4096;
    private const int CaptionLimit = 1024;

    public static IReadOnlyList<TelegramCard> Render(string heading, PromoCodePair pair, SubscriptionFormat format,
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

        var rendered = blocks.Select(block => block.SelectMany(RenderLine).ToArray()).ToArray();
        if (active.Count == 1 && ended.Count == 0 && active[0].Rewards is [{ ImageUrl: { } image }] &&
            IsHttps(image) && rendered.Select(JoinLines).Sum(block => block.Length + 2) - 2 <= CaptionLimit)
        {
            return [new TelegramCard(string.Join("\n\n", rendered.Select(block => JoinLines(block).Html)), image)];
        }

        var cards = new List<TelegramCard>();
        var buffer = new StringBuilder();
        var length = 0;
        foreach (var block in rendered)
        {
            var wholeBlock = JoinLines(block);
            if (wholeBlock.Length <= MessageLimit)
            {
                Append(wholeBlock, "\n\n");
                continue;
            }

            var separator = "\n\n";
            foreach (var line in block)
            {
                Append(line, separator);
                separator = "\n";
            }
        }

        if (length > 0)
        {
            cards.Add(new TelegramCard(buffer.ToString()));
        }

        return cards;

        void Append(Rendered content, string separator)
        {
            if (length > 0 && length + separator.Length + content.Length > MessageLimit)
            {
                cards.Add(new TelegramCard(buffer.ToString()));
                buffer.Clear();
                length = 0;
            }

            if (length > 0)
            {
                buffer.Append(separator);
                length += separator.Length;
            }

            buffer.Append(content.Html);
            length += content.Length;
        }
    }

    public static string Escape(string value) => WebUtility.HtmlEncode(value);

    private static List<Part[]> CodeBlock(PromoCodePair pair, SubscriptionFormat format, PromoCode code, bool expired)
    {
        var codePart = !expired && format == SubscriptionFormat.Link
            ? new Part(code.Code, Link: pair.GetRedemptionUrl(code.Code))
            : new Part(code.Code, "code");
        var result = new List<Part[]> { code.Region is { Length: > 0 } region ? [codePart, new($" {region}")] : [codePart] };
        result.AddRange(code.Rewards.Select(reward => new Part[]
        {
            new("• "), new(reward.DisplayText, Link: IsHttps(reward.Url) ? reward.Url : null)
        }));
        if (!string.IsNullOrWhiteSpace(code.Note))
        {
            result.Add([new(code.Note)]);
        }

        return result;
    }

    private static bool IsHttps(Uri? uri) => uri is { IsAbsoluteUri: true, Scheme: "https", UserInfo.Length: 0 };

    private static IEnumerable<Rendered> RenderLine(Part[] line)
    {
        var buffer = new StringBuilder();
        var length = 0;
        foreach (var part in line)
        {
            for (var start = 0; start < part.Text.Length;)
            {
                var size = Math.Min(MessageLimit - length, part.Text.Length - start);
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
    private sealed record Rendered(string Html, int Length);
}
