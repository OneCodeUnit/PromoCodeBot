using System.Net;
using PromoCodeBot.Catalog;

namespace PromoCodeBot.Game8;

public sealed class Game8PageClient(HttpClient httpClient, TimeProvider? timeProvider = null)
{
    internal const int MaxHtmlBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan RequestInterval = TimeSpan.FromSeconds(1);
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly SemaphoreSlim requestGate = new(1, 1);
    private long? lastFinished;

    /// <summary>Загружает страницы всех игр по очереди с паузой после каждого запроса к Game8.</summary>
    public Task<string> GetHtmlAsync(PromoGame game, CancellationToken token) => GetHtmlAsync(game.Pages.Single(page => page.SourceId == "game8"), token);

    public async Task<string> GetHtmlAsync(SourcePage pair, CancellationToken cancellationToken)
    {
        await requestGate.WaitAsync(cancellationToken);
        try
        {
            if (lastFinished is { } finished)
            {
                var remaining = RequestInterval - clock.GetElapsedTime(finished);
                while (remaining > TimeSpan.Zero)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)), clock, cancellationToken);
                    remaining = RequestInterval - clock.GetElapsedTime(finished);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await DownloadAsync(pair, cancellationToken);
            }
            finally
            {
                lastFinished = clock.GetTimestamp();
            }
        }
        finally
        {
            requestGate.Release();
        }
    }

    // Время ожидания очереди не входит в тайм-аут загрузки.
    private async Task<string> DownloadAsync(SourcePage pair, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(httpClient.Timeout);
        using var response = await httpClient.GetAsync(pair.SourceUrl, HttpCompletionOption.ResponseHeadersRead, timeout.Token);

        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw DescribeFailure(response, pair.SourceName);
        }

        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"{pair.SourceName} returned a response without a text/html content type.");
        }

        string html;
        try
        {
            await response.Content.LoadIntoBufferAsync(MaxHtmlBytes, timeout.Token);
            html = await response.Content.ReadAsStringAsync(timeout.Token);
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidDataException($"{pair.SourceName} returned HTML with an unsupported character encoding.", exception);
        }

        if (string.IsNullOrWhiteSpace(html))
        {
            throw new InvalidDataException($"{pair.SourceName} returned an empty HTML response.");
        }

        return html;
    }

    private static SourceHttpException DescribeFailure(HttpResponseMessage response, string sourceName)
    {
        var headers = response.Headers;
        var content = response.Content.Headers;
        var waf = headers.TryGetValues("x-amzn-waf-action", out var values)
            ? values.FirstOrDefault() switch { "challenge" => "challenge", "captcha" => "captcha", _ => "unknown" }
            : "absent";
        // Только выбранные поля. Тело, cookies и произвольные значения заголовков в журнал не попадают.
        var server = headers.Server.FirstOrDefault()?.Product?.Name ?? "-";
        var message = $"{sourceName} returned HTTP {(int)response.StatusCode}. x-amzn-waf-action={waf}, " +
            $"Server={server[..Math.Min(server.Length, 64)]}, Content-Type={content.ContentType?.MediaType ?? "-"}, " +
            $"Content-Length={content.ContentLength?.ToString() ?? "-"}, Retry-After={headers.RetryAfter?.ToString() ?? "-"}.";
        return new SourceHttpException(message, response.StatusCode, headers.RetryAfter, hasChallengeHeader: waf == "challenge");
    }
}
