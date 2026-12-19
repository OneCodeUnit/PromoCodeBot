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
    private readonly ChatRequestLimit limit = new(timeProvider);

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
            var stage = "startup";
            try
            {
                var identity = await bot.GetMe(stoppingToken);
                await bot.DeleteWebhook(dropPendingUpdates: false, cancellationToken: stoppingToken);
                await bot.SetMyCommands(Commands, scope: new BotCommandScopeAllPrivateChats(), cancellationToken: stoppingToken);
                var handler = new DefaultUpdateHandler((_, update, token) =>
                {
                    var chat = update.CallbackQuery?.From.Id ?? update.Message?.Chat.Id;
                    return chat is { } id && limit.Allow(id)
                        ? updates.HandleAsync(update, identity.Username, token) : Task.CompletedTask;
                },
                    (_, exception, source, token) =>
                    {
                        if (source != HandleErrorSource.HandleUpdateError && exception is ApiRequestException { ErrorCode: 401 or 403 })
                        {
                            throw exception;
                        }

                        if (source == HandleErrorSource.HandleUpdateError)
                        {
                            logger.LogWarning("Telegram update failed ({Failure}).", TelegramApiClient.DescribeFailure(exception));
                            return Task.CompletedTask;
                        }

                        return ReportAndWaitAsync(exception, source.ToString(), token);
                    });
                stage = "receive";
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
                await ReportAndWaitAsync(exception, stage, stoppingToken);
            }
        }
    }

    private Task ReportAndWaitAsync(Exception exception, string stage, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var delay = Math.Max(2, (exception as ApiRequestException)?.Parameters?.RetryAfter ?? 0);
        logger.LogWarning("Telegram {Stage} failed ({Failure}). Resuming in {DelaySeconds} s.",
            stage, TelegramApiClient.DescribeFailure(exception), delay);
        return Task.Delay(TimeSpan.FromSeconds(delay), timeProvider, token);
    }
}
