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
    public async Task ConcurrentCallsWaitOneSecondFromCompletionEvenAfterAnError()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(5));
        var clock = new TimerClock(DateTimeOffset.UnixEpoch);
        var handler = new QueuedHandler();
        using var http = new HttpClient(handler);
        var client = new Game8PageClient(http, clock);

        var first = client.GetHtmlAsync(Pair, stop.Token);
        var second = client.GetHtmlAsync(PromoCodePair.PetitPlanetGame8, stop.Token);
        clock.Now = clock.Now.AddSeconds(3);
        Assert.Equal([Pair.SourceUrl], handler.Requests);
        Assert.False(clock.Timers.Reader.TryRead(out _));

        handler.FirstResponse.SetResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        await Assert.ThrowsAsync<HttpRequestException>(() => first);
        var pause = await clock.Timers.Reader.ReadAsync(stop.Token);
        Assert.Equal(TimeSpan.FromSeconds(1), pause.DueAfter);
        Assert.Equal([Pair.SourceUrl], handler.Requests);
        clock.Now += pause.DueAfter;
        pause.Fire();
        Assert.Equal("ok", await second.WaitAsync(stop.Token));
        Assert.Equal([Pair.SourceUrl, PromoCodePair.PetitPlanetGame8.SourceUrl], handler.Requests);
    }

    [Fact]
    public async Task CancelledWaitDoesNotSendARequestOrRestartTheInterval()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(5));
        var clock = new TimerClock(DateTimeOffset.UnixEpoch);
        var handler = new QueuedHandler();
        using var http = new HttpClient(handler);
        var client = new Game8PageClient(http, clock);
        handler.FirstResponse.SetResult(QueuedHandler.Success());
        await client.GetHtmlAsync(Pair, stop.Token);

        clock.Now = clock.Now.AddMilliseconds(350);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        var waiting = client.GetHtmlAsync(PromoCodePair.PetitPlanetGame8, cancelled.Token);
        var pause = await clock.Timers.Reader.ReadAsync(stop.Token);
        Assert.Equal(TimeSpan.FromMilliseconds(650), pause.DueAfter);
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        clock.Now += pause.DueAfter;
        Assert.Equal("ok", await client.GetHtmlAsync(PromoCodePair.GenshinImpactGame8, stop.Token));
        Assert.Equal([Pair.SourceUrl, PromoCodePair.GenshinImpactGame8.SourceUrl], handler.Requests);
        Assert.False(clock.Timers.Reader.TryRead(out _));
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

    private sealed class QueuedHandler : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        public TaskCompletionSource<HttpResponseMessage> FirstResponse { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Requests.Count == 1 ? FirstResponse.Task.WaitAsync(cancellationToken) : Task.FromResult(Success());
        }

        public static HttpResponseMessage Success() => new(HttpStatusCode.OK)
        {
            Content = new StringContent("ok", Encoding.UTF8, "text/html")
        };
    }

    private sealed class StubHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(Pair.SourceUrl, request.RequestUri);
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task RedirectIsRejectedWithoutReplacingTheArticle()
    {
        using var http = CreateClient(HttpStatusCode.Redirect, "redirect");
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            new Game8PageClient(http).GetHtmlAsync(Pair, TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.Redirect, error.StatusCode);
    }
}
