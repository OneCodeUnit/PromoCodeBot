using System.Globalization;
using System.Net;
using System.Text;
using PromoCodeBot.Catalog;
using PromoCodeBot.Storage;

namespace PromoCodeBot.Telegram;

internal static partial class TelegramCards
{
    private const int MessageLimit = 4096;
    internal const int HtmlByteLimit = 32 * 1024;
    // У каждой строки карточки не более одной ссылки. Этот предел оставляет место
    // для заголовка, тега и кодированного текста даже на строке в 4096 символов.
    private const int LinkByteLimit = 2048;
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
    /// <summary>Формирует HTML-карточки каталога и разбивает их по ограничению Telegram на длину сообщения.</summary>
    public static IReadOnlyList<string> Render(string heading, PromoGame pair,
        IReadOnlyList<PromoCode> active, string? note = null)
    {
        var blocks = new List<IReadOnlyList<Part[]>> { new Part[][] { [new(heading, "b")] } };
        if (active.Count == 0)
        {
            blocks.Add(new Part[][] { [new("Действующих кодов нет.")] });
        }

        blocks.AddRange(active.Select(code => CodeBlock(pair, code)));
        if (!string.IsNullOrWhiteSpace(note))
        {
            blocks.Add(new Part[][] { [new(note)] });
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

    public static DeliveryDraft Plan(PromoGame pair, DeliveryKind kind, IReadOnlyList<DeliveryItem> items)
    {
        // План хранит обе версии каждого фрагмента, чтобы формат подписки можно было применить при отправке.
        var title = $"{pair.GameName} — {(kind == DeliveryKind.Welcome ? "действующие коды" : "новые коды")}";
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
            var text = CodeBlock(pair, item.Code).SelectMany(line => RenderLine(line, limit)).ToArray();
            var link = text;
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

    private static List<Part[]> CodeBlock(PromoGame pair, PromoCode code)
    {
        var line = new List<Part> { new(code.Code, "code") };
        if (RedemptionLink(pair, code.Code) is { } link)
        {
            line.Add(new(" · "));
            line.Add(new("Активировать", Link: link));
        }
        if (!string.IsNullOrEmpty(code.Region))
        {
            line.Add(new($" {code.Region}"));
        }
        var result = new List<Part[]> { line.ToArray() };
        if (code.Sources.Length > 0)
        {
            var names = code.Sources.Select(id => pair.Pages.FirstOrDefault(page => page.SourceId == id)?.SourceName ?? id);
            result.Add([new($"Источники — {string.Join(", ", names)}")]);
        }
        if (code.SourceDateAdded is { } dateAdded &&
            DateOnly.TryParseExact($"2000-{dateAdded}", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            result.Add([new($"Добавлен на Game8 {date.ToString("d MMMM", Russian)}")]);
        }

        var rewardLabels = RewardLocalization.For(pair.Game);
        foreach (var reward in code.Rewards)
        {
            var (name, emoji) = rewardLabels is not null && rewardLabels.TryGetValue(reward.Name, out var localized)
                ? localized : (reward.Name, "🎁");
            result.Add([new($"{emoji} "), new((reward with { Name = name }).DisplayText)]);
        }
        if (!string.IsNullOrWhiteSpace(code.Note))
        {
            result.Add([new(code.Note)]);
        }

        return result;
    }

    private static Uri? RedemptionLink(PromoGame pair, string code)
    {
        var url = code.Length <= LinkByteLimit ? pair.GetRedemptionUrl(code) : null;
        return url is not null && FitsLink(url) ? url : null;
    }

    private static bool FitsLink(Uri uri) => uri.AbsoluteUri.Length <= LinkByteLimit &&
        Encoding.UTF8.GetByteCount(Escape(uri.AbsoluteUri)) <= LinkByteLimit;
}
