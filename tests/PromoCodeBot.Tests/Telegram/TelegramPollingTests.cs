using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PromoCodeBot.Catalog;
using PromoCodeBot.Game8;
using PromoCodeBot.Scheduling;
using PromoCodeBot.Storage;
using PromoCodeBot.Telegram;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace PromoCodeBot.Tests;
public sealed class TelegramPollingTests : TelegramTestContext
{
    [Fact]
    public async Task WorkerRegistersCommandsAndReceivesMessagesThroughLongPolling()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(10));
        api.ReturnStartFromPolling = true;
        api.FailFirstGetMe = true;
        var timerClock = new TimerClock(clock.Now);
        using var worker = new TelegramWorker(bot, updates, timerClock, NullLogger<TelegramWorker>.Instance);
        await worker.StartAsync(cancellation.Token);
        try
        {
            var retry = await timerClock.Timers.Reader.ReadAsync(cancellation.Token);
            Assert.Equal(TimeSpan.FromSeconds(2), retry.DueAfter);
            retry.Fire();
            await api.SecondPoll.Task.WaitAsync(cancellation.Token);
            Assert.Equal(2, api.Count("getMe"));
            var commands = api.Last("setMyCommands").Payload.GetProperty("commands").EnumerateArray()
                .Select(command => command.GetProperty("command").GetString());
            Assert.Equal(["start", "subscribe", "subscriptions", "unsubscribe", "codes", "new", "notifications"], commands);
            Assert.Equal("all_private_chats", api.Last("setMyCommands").Payload.GetProperty("scope").GetProperty("type").GetString());
            Assert.False(api.Last("deleteWebhook").Payload.TryGetProperty("drop_pending_updates", out var drop) && drop.GetBoolean());
            var requests = api.Calls.Where(call => call.Method == "getUpdates").ToArray();
            Assert.All(requests, call => Assert.Equal(30, call.Payload.GetProperty("timeout").GetInt32()));
            Assert.Equal(110, http.Timeout.TotalSeconds);
            var allowed = requests[0].Payload.GetProperty("allowed_updates").EnumerateArray()
                .Select(update => update.GetString());
            Assert.Equal(["message", "callback_query"], allowed);
            Assert.Contains("subscribe", Buttons(api.Last("sendMessage")));
        }
        finally
        {
            await worker.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData("reset", "ConnectionReset")]
    [InlineData("timeout", "TimeoutException")]
    [InlineData("gateway", "HTTP 502")]
    [InlineData("throttled", "API 429")]
    [InlineData("send", "NameResolutionError")]
    public async Task WorkerLogsTheCauseWithoutSecretsAndContinuesPolling(string problem, string expected)
    {
        const string sensitive = "private-response 9000000001 https://api.telegram.org/bot123456789:secret/getUpdates";
        api.ReturnStartFromPolling = true;
        if (problem == "send")
        {
            api.OverrideSend = _ => throw new HttpRequestException(HttpRequestError.NameResolutionError, sensitive);
        }
        else
        {
            api.FirstPoll = () => problem switch
            {
                "reset" => throw new HttpRequestException(HttpRequestError.ConnectionError, sensitive,
                    new SocketException((int)SocketError.ConnectionReset)),
                "timeout" => throw new TaskCanceledException(sensitive, new TimeoutException(sensitive)),
                "gateway" => FakeApi.Reply(HttpStatusCode.BadGateway, $"<html>{sensitive}</html>"),
                _ => FakeApi.Reply(HttpStatusCode.TooManyRequests, JsonSerializer.Serialize(new
                {
                    ok = false, error_code = 429, description = sensitive, parameters = new { retry_after = 3 }
                }))
            };
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(10));
        var logger = new TestLogger<TelegramWorker>();
        var timerClock = new TimerClock(clock.Now);
        using var worker = new TelegramWorker(bot, updates, timerClock, logger);
        await worker.StartAsync(cancellation.Token);
        try
        {
            if (problem != "send")
            {
                var retry = await timerClock.Timers.Reader.ReadAsync(cancellation.Token);
                Assert.Equal(TimeSpan.FromSeconds(problem == "throttled" ? 3 : 2), retry.DueAfter);
                retry.Fire();
            }
            await api.SecondPoll.Task.WaitAsync(cancellation.Token);
        }
        finally
        {
            await worker.StopAsync(TestContext.Current.CancellationToken);
        }

        var warning = Assert.Single(logger.Messages);
        Assert.Contains(problem == "send" ? "update failed" : "PollingError", warning);
        Assert.Contains(problem == "send" ? "sendMessage after" : "getUpdates after", warning);
        Assert.Contains(expected, warning);
        if (problem == "send")
        {
            Assert.False(timerClock.Timers.Reader.TryRead(out _));
        }
        else
        {
            Assert.Contains(problem == "throttled" ? "Resuming in 3 s" : "Resuming in 2 s", warning);
        }
        Assert.DoesNotContain("private-response", warning);
        Assert.DoesNotContain("123456789:", warning);
        Assert.DoesNotContain("9000000001", warning);
        Assert.DoesNotContain("api.telegram.org", warning);
        Assert.Equal(1, api.Count("getMe"));
        Assert.Equal(2, api.Count("getUpdates"));
    }

    [Theory]
    [InlineData("getMe", HttpStatusCode.Unauthorized)]
    [InlineData("getMe", HttpStatusCode.Forbidden)]
    [InlineData("getUpdates", HttpStatusCode.Unauthorized)]
    public async Task HostStopsWhenTelegramRejectsBotAuthorization(string method, HttpStatusCode status)
    {
        api.AuthorizationFailure = (method, status);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var worker = new TelegramWorker(bot, updates, clock, NullLogger<TelegramWorker>.Instance);
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<IHostedService>(worker);
        using var host = builder.Build();
        var stopping = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = stopping.Register(() => stopped.TrySetResult());
        await host.StartAsync(timeout.Token);
        await stopped.Task.WaitAsync(timeout.Token);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StopAsync(timeout.Token));
        Assert.Contains($"API status {(int)status}", failure.Message);
        Assert.Null(failure.InnerException);
        Assert.Equal(method, api.Calls.Last().Method);
    }
}
