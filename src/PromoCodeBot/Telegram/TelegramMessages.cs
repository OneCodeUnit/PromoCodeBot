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
        catch (ApiRequestException exception) when (exception.ErrorCode == 400 &&
            (exception.Message.Contains("message to edit not found", StringComparison.OrdinalIgnoreCase) ||
             exception.Message.Contains("message can't be edited", StringComparison.OrdinalIgnoreCase)))
        {
            await MenuAsync(target with { MessageId = null }, html, keyboard);
        }
    }

    /// <summary>Отправляет HTML-сообщение в чат без предпросмотра ссылок.</summary>
    public async Task SendTextAsync(long chatId, string html, CancellationToken token)
    {
        try
        {
            await bot.SendMessage(chatId, html, parseMode: ParseMode.Html, linkPreviewOptions: DisabledPreview, cancellationToken: token);
        }
        catch (ApiRequestException error) when (error.ErrorCode == 400 &&
            error.Message.Contains("can't parse entities", StringComparison.OrdinalIgnoreCase))
        {
            var text = System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", ""));
            await bot.SendMessage(chatId, text, linkPreviewOptions: DisabledPreview, cancellationToken: token);
        }
    }
}
