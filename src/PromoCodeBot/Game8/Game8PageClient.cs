using System.Net;
using PromoCodeBot.Catalog;

namespace PromoCodeBot.Game8;

public sealed class Game8PageClient(HttpClient httpClient)
{
    public async Task<string> GetHtmlAsync(PromoCodePair pair, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(pair.SourceUrl, cancellationToken);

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
            html = await response.Content.ReadAsStringAsync(cancellationToken);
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
