using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace PromoCodeBot.Telegram;

internal readonly record struct ChatTarget(long Id, int? MessageId, CancellationToken Token);

internal sealed class TelegramMessages(ITelegramBotClient bot, ILogger<TelegramMessages>? logger = null)
{
    private static readonly LinkPreviewOptions DisabledPreview = new() { IsDisabled = true };
    private static readonly InlineKeyboardMarkup EmptyKeyboard = new(Array.Empty<InlineKeyboardButton[]>());

    /// <summary>Обновляет существующее меню или отправляет новое, если редактирование невозможно.</summary>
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

    /// <summary>Отправляет карточки каталога как отдельные сообщения, сохраняя клавиатуру у последней карточки.</summary>
    public async Task ShowCatalogCardsAsync(
        ChatTarget target, string pairId, string command, IReadOnlyList<string> cards, InlineKeyboardMarkup keyboard)
    {
        var firstUnsent = 0;
        if (target.MessageId is not null)
        {
            if (!await MenuAsync(target, cards[0], cards.Count == 1 ? keyboard : null))
            {
                return;
            }

            logger?.LogInformation(
                "Telegram updated promo code card {Part}/{PartCount} for {PairId} (/{Command}) in chat {ChatId}.",
                1, cards.Count, pairId, command, target.Id);
            firstUnsent = 1;
        }

        for (var index = firstUnsent; index < cards.Count; index++)
        {
            var markup = index == cards.Count - 1 ? keyboard : null;
            await MenuAsync(target with { MessageId = null }, cards[index], markup);
            logger?.LogInformation(
                "Telegram sent promo code card {Part}/{PartCount} for {PairId} (/{Command}) to chat {ChatId}.",
                index + 1, cards.Count, pairId, command, target.Id);
        }
    }

    /// <summary>Отправляет HTML-сообщение в чат без предпросмотра ссылок.</summary>
    public Task SendTextAsync(long chatId, string html, CancellationToken token) =>
        bot.SendMessage(chatId, html, parseMode: ParseMode.Html, linkPreviewOptions: DisabledPreview, cancellationToken: token);
}
