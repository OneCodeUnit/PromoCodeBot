using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace PromoCodeBot.Telegram;

internal readonly record struct ChatTarget(long Id, int? MessageId, CancellationToken Token);

internal sealed class TelegramMessages(ITelegramBotClient bot)
{
    private static readonly LinkPreviewOptions DisabledPreview = new() { IsDisabled = true };
    private static readonly InlineKeyboardMarkup EmptyKeyboard = new(Array.Empty<InlineKeyboardButton[]>());

    public async Task<bool> MenuAsync(ChatTarget target, string html, InlineKeyboardMarkup? keyboard = null)
    {
        if (target.MessageId is not { } messageId)
        {
            await bot.SendMessage(target.Id, html, parseMode: ParseMode.Html, replyMarkup: keyboard,
                linkPreviewOptions: DisabledPreview, cancellationToken: target.Token);
            return true;
        }

        try
        {
            await bot.EditMessageText(target.Id, messageId, html, parseMode: ParseMode.Html, replyMarkup: keyboard ?? EmptyKeyboard,
                linkPreviewOptions: DisabledPreview, cancellationToken: target.Token);
            return true;
        }
        catch (ApiRequestException exception) when (exception.ErrorCode == 400 &&
            exception.Message.Contains("message is not modified", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
    }

    public async Task ShowCatalogCardsAsync(ChatTarget target, IReadOnlyList<TelegramCard> cards)
    {
        if (target.MessageId is not null)
        {
            var first = cards[0];
            var useEdit = first.PhotoUrl is null;
            if (!await MenuAsync(target, useEdit ? first.Html : "Промокоды выбранной пары"))
            {
                return;
            }

            if (useEdit)
            {
                cards = cards.Skip(1).ToArray();
            }
        }

        await SendCardsAsync(target, cards);
    }

    public async Task SendCardsAsync(ChatTarget target, IReadOnlyList<TelegramCard> cards)
    {
        foreach (var card in cards)
        {
            if (card.PhotoUrl is { } photo)
            {
                try
                {
                    await bot.SendPhoto(target.Id, InputFile.FromUri(photo), caption: card.Html, parseMode: ParseMode.Html,
                        cancellationToken: target.Token);
                    continue;
                }
                catch (ApiRequestException exception) when (exception.ErrorCode == 400)
                {
                    // A rejected photo can fall back to the same caption as text.
                }
            }

            await bot.SendMessage(target.Id, card.Html, parseMode: ParseMode.Html, linkPreviewOptions: DisabledPreview,
                cancellationToken: target.Token);
        }
    }
}
