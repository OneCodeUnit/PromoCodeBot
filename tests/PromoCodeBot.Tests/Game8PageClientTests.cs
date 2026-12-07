using System.Net;
using System.Text;
using PromoCodeBot.Catalog;
using PromoCodeBot.Game8;

namespace PromoCodeBot.Tests;

public sealed class Game8PageClientTests
{
    private static readonly PromoCodePair Pair = PromoCodePair.ZenlessZoneZeroGame8;

    [Fact]
    public async Task GetsHtmlFromTheConfiguredArticle()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Game8", "zzz-codes.html");
        var html = await File.ReadAllTextAsync(fixture, cancellationToken);
        using var httpClient = CreateClient(HttpStatusCode.OK, html);

        var result = await new Game8PageClient(httpClient).GetHtmlAsync(Pair, cancellationToken);

        Assert.Equal(html, result);
    }

    [Fact]
    public async Task RejectsAcceptedResponseWithEmptyBody()
    {
        using var httpClient = CreateClient(HttpStatusCode.Accepted, "");

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            new Game8PageClient(httpClient).GetHtmlAsync(Pair, TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.Accepted, exception.StatusCode);
    }

    [Theory]
    [InlineData("text/html", " ")]
    [InlineData("application/json", "{}")]
    public async Task RejectsInvalidBody(string mediaType, string body)
    {
        using var httpClient = CreateClient(HttpStatusCode.OK, body, mediaType);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new Game8PageClient(httpClient).GetHtmlAsync(Pair, TestContext.Current.CancellationToken));
    }

    private static HttpClient CreateClient(HttpStatusCode status, string body, string mediaType = "text/html") =>
        new(new StubHandler(new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, mediaType)
        }));

    private sealed class StubHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(Pair.SourceUrl, request.RequestUri);
            return Task.FromResult(response);
        }
    }
}
