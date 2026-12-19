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

    /// <summary>Обновляет существующее меню или отправляет новое, если редактирование невозможно.</summary>
    public async Task MenuAsync(ChatTarget target, string html, InlineKeyboardMarkup? keyboard = null)
    {
        if (target.MessageId is not { } messageId)
        {
            await bot.SendMessage(target.Id, html, parseMode: ParseMode.Html, replyMarkup: keyboard,
                linkPreviewOptions: DisabledPreview, cancellationToken: target.Token);
            return;
        }

        try
        {
            await bot.EditMessageText(target.Id, messageId, html, parseMode: ParseMode.Html, replyMarkup: keyboard ?? EmptyKeyboard,
                linkPreviewOptions: DisabledPreview, cancellationToken: target.Token);
        }
        catch (ApiRequestException exception) when (exception.ErrorCode == 400 &&
            exception.Message.Contains("message is not modified", StringComparison.OrdinalIgnoreCase))
        {
            // Telegram уже показывает это сообщение.
        }
    }

    /// <summary>Отправляет HTML-сообщение в чат без предпросмотра ссылок.</summary>
    public Task SendTextAsync(long chatId, string html, CancellationToken token) =>
        bot.SendMessage(chatId, html, parseMode: ParseMode.Html, linkPreviewOptions: DisabledPreview, cancellationToken: token);
}
