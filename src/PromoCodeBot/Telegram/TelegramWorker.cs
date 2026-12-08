using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace PromoCodeBot.Telegram;

internal sealed class TelegramWorker(
    ITelegramBotClient bot,
    TelegramUpdateHandler updates,
    TimeProvider timeProvider,
    ILogger<TelegramWorker> logger) : BackgroundService
{
    private static readonly BotCommand[] Commands =
    [
        new("start", "Показать главное меню"),
        new("subscribe", "Подписаться на промокоды"),
        new("subscriptions", "Мои подписки"),
        new("unsubscribe", "Отписаться или удалить свои данные"),
        new("codes", "Посмотреть все коды"),
        new("new", "Посмотреть новые коды"),
        new("notifications", "Выбрать час уведомлений")
    ];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var identity = await bot.GetMe(stoppingToken);
                await bot.DeleteWebhook(dropPendingUpdates: false, cancellationToken: stoppingToken);
                await bot.SetMyCommands(Commands, scope: new BotCommandScopeAllPrivateChats(), cancellationToken: stoppingToken);
                var handler = new DefaultUpdateHandler((_, update, token) => updates.HandleAsync(update, identity.Username, token),
                    (_, exception, source, token) =>
                    {
                        if (source != HandleErrorSource.HandleUpdateError && exception is ApiRequestException { ErrorCode: 401 or 403 })
                        {
                            throw exception;
                        }

                        return ReportAndWaitAsync(exception, token);
                    });
                await bot.ReceiveAsync(handler,
                    new ReceiverOptions { AllowedUpdates = [UpdateType.Message, UpdateType.CallbackQuery] }, stoppingToken);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (ApiRequestException exception) when (exception.ErrorCode is 401 or 403)
            {
                throw new InvalidOperationException(
                    $"Telegram authorization failed with API status {exception.ErrorCode}. Check the configured bot token.");
            }
            catch (Exception exception) when (exception is HttpRequestException or RequestException or OperationCanceledException)
            {
                await ReportAndWaitAsync(exception, stoppingToken);
            }
        }
    }

    private Task ReportAndWaitAsync(Exception exception, CancellationToken token)
    {
        var api = exception as ApiRequestException;
        logger.LogWarning("Telegram request or update failed ({ErrorType}, API status {Status}).",
            exception.GetType().Name, api?.ErrorCode);
        return Task.Delay(TimeSpan.FromSeconds(Math.Max(2, api?.Parameters?.RetryAfter ?? 0)), timeProvider, token);
    }
}
