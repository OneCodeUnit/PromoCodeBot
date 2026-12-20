using System.Net;
using System.Net.Http.Headers;

namespace PromoCodeBot.Catalog;

internal sealed class SourceHttpException(string message, HttpStatusCode status, RetryConditionHeaderValue? retryAfter)
    : HttpRequestException(message, null, status)
{
    public DateTimeOffset? RetryAfter(DateTimeOffset now) =>
        retryAfter?.Delta is { } delay ? now + delay : retryAfter?.Date;
}
