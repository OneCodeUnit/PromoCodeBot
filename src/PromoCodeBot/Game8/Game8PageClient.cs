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
    public async Task<string> GetHtmlAsync(PromoCodePair pair, CancellationToken cancellationToken)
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
    private async Task<string> DownloadAsync(PromoCodePair pair, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(httpClient.Timeout);
        using var response = await httpClient.GetAsync(pair.SourceUrl, HttpCompletionOption.ResponseHeadersRead, timeout.Token);

        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new HttpRequestException(
                $"Game8 returned HTTP {(int)response.StatusCode}.",
                inner: null,
                response.StatusCode);
        }

        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Game8 returned a response without a text/html content type.");
        }

        string html;
        try
        {
            await response.Content.LoadIntoBufferAsync(MaxHtmlBytes, timeout.Token);
            html = await response.Content.ReadAsStringAsync(timeout.Token);
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidDataException("Game8 returned HTML with an unsupported character encoding.", exception);
        }

        if (string.IsNullOrWhiteSpace(html))
        {
            throw new InvalidDataException("Game8 returned an empty HTML response.");
        }

        return html;
    }
}
