using System.Text;

namespace PromoCodeBot.Telegram;

internal static partial class TelegramCards
{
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
