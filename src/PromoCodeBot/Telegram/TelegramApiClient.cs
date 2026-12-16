using System.Diagnostics;
using System.Net.Sockets;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Requests;
using Telegram.Bot.Requests.Abstractions;

namespace PromoCodeBot.Telegram;

internal sealed class TelegramApiClient(string token, HttpClient http)
    : TelegramBotClient(new TelegramBotClientOptions(token) { RetryCount = 0 }, http)
{
    private const int PollSeconds = 30;
    private static readonly object RequestInfo = new();

    public override async Task<TResponse> SendRequest<TResponse>(
        IRequest<TResponse> request, CancellationToken cancellationToken = default)
    {
        // ReceiveAsync передаёт в getUpdates весь тайм-аут HttpClient.
        // Оставляем запас на установку соединения и получение ответа.
        if (request is GetUpdatesRequest { Timeout: > PollSeconds } poll)
        {
            poll.Timeout = PollSeconds;
        }

        var start = Stopwatch.GetTimestamp();
        try
        {
            return await base.SendRequest(request, cancellationToken);
        }
        catch (Exception error) when (error is RequestException or HttpRequestException or OperationCanceledException)
        {
            // Сохраняем исходный тип исключения для обработки 401, 403 и 429.
            error.Data[RequestInfo] = $"{request.MethodName} after {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} ms";
            throw;
        }
    }

    internal static string DescribeFailure(Exception error)
    {
        // URL содержит токен, а текст исключения и тело ответа могут содержать данные чата.
        var details = new List<string>();
        if (error.Data[RequestInfo] is string request)
        {
            details.Add(request);
        }

        for (var cause = error; cause is not null; cause = cause.InnerException)
        {
            details.Add(cause.GetType().Name);
            switch (cause)
            {
                case ApiRequestException api:
                    details.Add($"API {api.ErrorCode}");
                    break;
                case RequestException { HttpStatusCode: { } status }:
                    details.Add($"HTTP {(int)status}");
                    break;
                case HttpRequestException requestError:
                    details.Add(requestError.HttpRequestError.ToString());
                    if (requestError.StatusCode is { } httpStatus)
                    {
                        details.Add($"HTTP {(int)httpStatus}");
                    }
                    break;
                case HttpIOException io:
                    details.Add(io.HttpRequestError.ToString());
                    break;
                case SocketException socket:
                    details.Add(socket.SocketErrorCode.ToString());
                    break;
            }
        }

        return string.Join(" / ", details);
    }
}
