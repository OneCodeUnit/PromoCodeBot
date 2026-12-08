using System.Net;
using PromoCodeBot.Catalog;

namespace PromoCodeBot.Game8;

public sealed class Game8PageClient(HttpClient httpClient)
{
    internal const int MaxHtmlBytes = 4 * 1024 * 1024;

    /// <summary>Загружает страницу источника с ограничением времени и размера ответа.</summary>
    /// <remarks>Ответ принимается только при HTTP 200 и типе text/html; ошибки сети и формата передаются вызывающему коду.</remarks>
    public async Task<string> GetHtmlAsync(PromoCodePair pair, CancellationToken cancellationToken)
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
