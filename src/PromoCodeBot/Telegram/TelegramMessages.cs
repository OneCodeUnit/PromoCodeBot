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

    /// <summary>Показывает одну страницу каталога вместе с навигацией.</summary>
    public async Task ShowCatalogCardAsync(
        ChatTarget target, string pairId, string command, string card, int page, int count, InlineKeyboardMarkup keyboard)
    {
        if (!await MenuAsync(target, card, keyboard))
        {
            return;
        }

        if (target.MessageId is null)
        {
            logger?.LogInformation(
                "Telegram sent promo code card {Part}/{PartCount} for {PairId} (/{Command}) to chat {ChatId}.",
                page + 1, count, pairId, command, target.Id);
        }
        else
        {
            logger?.LogInformation(
                "Telegram updated promo code card {Part}/{PartCount} for {PairId} (/{Command}) in chat {ChatId}.",
                page + 1, count, pairId, command, target.Id);
        }
    }

    /// <summary>Отправляет HTML-сообщение в чат без предпросмотра ссылок.</summary>
    public Task SendTextAsync(long chatId, string html, CancellationToken token) =>
        bot.SendMessage(chatId, html, parseMode: ParseMode.Html, linkPreviewOptions: DisabledPreview, cancellationToken: token);
}
