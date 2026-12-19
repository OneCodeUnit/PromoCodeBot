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
public abstract class TelegramTestContext : IDisposable
{
    private protected const string DatabaseKey = "promocodebot-telegram-test-key";
    private protected const long Owner = 9_000_000_001;
    private protected const long Other = 9_000_000_002;
    private protected static readonly PromoCodePair Pair = PromoCodePair.ZenlessZoneZeroGame8;
    private protected static readonly PromoCodePair PetitPlanet = PromoCodePair.PetitPlanetGame8;
    private protected static readonly PromoCodePair[] Pairs = [Pair, PetitPlanet];
    private protected static readonly TimeZoneInfo Moscow = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");
    private protected static readonly DateOnly FirstDay = new(2026, 12, 7);
    private protected readonly string path = Path.Combine(Path.GetTempPath(), $"promocodebot-telegram-{Guid.NewGuid():N}", "bot.db");
    private protected readonly TestClock clock = new(new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero));
    private protected readonly FakeApi api = new();
    private protected readonly HttpClient http;
    private protected readonly ITelegramBotClient bot;
    private protected readonly TelegramUpdateHandler updates;
    private protected readonly PromoCodeStore store;

    protected TelegramTestContext()
    {
        var database = new SqliteDatabase(path, DatabaseKey);
        database.Initialize(Moscow, Pairs);
        store = new PromoCodeStore(database, clock, Moscow);
        http = new HttpClient(api) { Timeout = TimeSpan.FromSeconds(110) };
        bot = new TelegramApiClient("123456789:ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghi", http);
        updates = new TelegramUpdateHandler(bot, new TelegramMessages(bot), store, Pairs, Moscow);
    }
    private protected Task Command(string text) => updates.HandleAsync(
        new Update { Message = new Message { Id = 1, Chat = new Chat { Id = Owner, Type = ChatType.Private }, Text = text } },
        "PromoTestBot", TestContext.Current.CancellationToken);

    private protected PromoCodeStore ReopenStore()
    {
        var database = new SqliteDatabase(path, DatabaseKey);
        database.Initialize(Moscow, Pairs);
        return new PromoCodeStore(database, clock, Moscow);
    }

    private protected TelegramDeliveryWorker CreateDeliveryWorker(PromoCodeStore? storage = null)
    {
        var targetStore = storage ?? store;
        return new TelegramDeliveryWorker(targetStore, new HourlyNotificationQueue(targetStore, clock, Moscow),
            new TelegramMessages(bot), Pairs, clock, NullLogger<TelegramDeliveryWorker>.Instance);
    }

    private protected async Task DrainDeliveriesAsync(TelegramDeliveryWorker delivery, CancellationToken token)
    {
        for (var iteration = 0; iteration < 16; iteration++)
        {
            if (await delivery.RunOneAsync(token) is not { } next)
            {
                return;
            }

            if (next > clock.Now)
            {
                clock.Now = next;
            }
        }

        Assert.Fail("Pending Telegram deliveries did not drain.");
    }

    private protected Task Callback(string data, long chat = Owner, long? sender = null, InlineKeyboardMarkup? markup = null,
        TelegramUpdateHandler? handler = null) => (handler ?? updates).HandleAsync(
        new Update
        {
            CallbackQuery = new CallbackQuery
            {
                Id = "callback",
                Data = data,
                From = new User { Id = sender ?? chat, FirstName = "Test" },
                Message = new Message { Id = 2, Chat = new Chat { Id = chat, Type = ChatType.Private }, ReplyMarkup = markup }
            }
        }, "PromoTestBot", TestContext.Current.CancellationToken);

    private protected void Apply(params PromoCode[] codes) =>
        Assert.True(store.ApplySnapshot(Pair.Id, FirstDay, 1, new PromoCodeSnapshot(codes, null)));

    private protected static PromoCode Code(string value) =>
        new(value, value, null, [new PromoCodeReward("Polychrome", 120, null)], PromoCodeSection.Active, null, null, false);

    private protected static PromoCode Expired() =>
        Code("EXPIRED") with { Sections = PromoCodeSection.Livestream, DeclaredExpired = true, Note = "Game8 says <expired>." };

    private protected static string Text(ApiCall call) => call.Payload.GetProperty("text").GetString()!;

    private protected static long ChatId(ApiCall call) =>
        long.Parse(call.Payload.GetProperty("chat_id").ToString(), System.Globalization.CultureInfo.InvariantCulture);

    private protected static string DatedLine(string dayAndMonth) => $"\nДобавлен на Game8 {dayAndMonth}\n";

    private protected static string?[] Buttons(ApiCall call) =>
        call.Payload.GetProperty("reply_markup").GetProperty("inline_keyboard").EnumerateArray()
            .SelectMany(row => row.EnumerateArray()).Select(button => button.GetProperty("callback_data").GetString()).ToArray();

    private protected static string ButtonData(ApiCall call, string label) =>
        call.Payload.GetProperty("reply_markup").GetProperty("inline_keyboard").EnumerateArray()
            .SelectMany(row => row.EnumerateArray())
            .Single(button => button.GetProperty("text").GetString() == label)
            .GetProperty("callback_data").GetString()!;

    public void Dispose()
    {
        http.Dispose();
        using var connection = new SqliteDatabase(path, DatabaseKey).CreateConnection();
        SqliteConnection.ClearPool(connection);
        System.IO.File.Delete(path);
        System.IO.File.Delete(path + "-wal");
        System.IO.File.Delete(path + "-shm");
        Directory.Delete(Path.GetDirectoryName(path)!);
    }

    private protected sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private protected sealed class FixtureHttpHandler(IReadOnlyDictionary<Uri, string> pages, List<Uri> requested) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var url = request.RequestUri!;
            requested.Add(url);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(pages[url], Encoding.UTF8, "text/html")
            });
        }
    }

    private protected sealed record ApiCall(string Method, JsonElement Payload);

    private protected sealed class TestLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    private protected sealed class FakeApi : HttpMessageHandler
    {
        public ConcurrentQueue<ApiCall> Calls { get; } = new();
        public bool RejectRepeatedEdits { get; set; }
        public bool MissingMenu { get; set; }
        public bool RejectNextEdit { get; set; }
        public Func<ApiCall, HttpResponseMessage?>? OverrideSend { get; set; }
        public Func<ApiCall, CancellationToken, Task>? OverrideSendAsync { get; set; }
        public bool FailFirstGetMe { get; set; }
        public (string Method, HttpStatusCode Status)? AuthorizationFailure { get; set; }
        public bool ReturnStartFromPolling { get; set; }
        public Func<HttpResponseMessage>? FirstPoll { get; set; }
        public TaskCompletionSource SecondPoll { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int polls;
        private string? lastEdit;

        public int Count(string method) => Calls.Count(call => call.Method == method);
        public ApiCall Last(string method) => Calls.Last(call => call.Method == method);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var method = request.RequestUri!.Segments[^1];
            var body = request.Content is null ? "{}" : await request.Content.ReadAsStringAsync(cancellationToken);
            using var json = JsonDocument.Parse(body);
            var call = new ApiCall(method, json.RootElement.Clone());
            Calls.Enqueue(call);
            if (method == "getMe" && FailFirstGetMe && Count(method) == 1)
            {
                throw new HttpRequestException("Temporary network outage");
            }

            if (AuthorizationFailure is { } rejected && method == rejected.Method)
            {
                var status = rejected.Status;
                return Reply(status, JsonSerializer.Serialize(new { ok = false, error_code = (int)status, description = status.ToString() }));
            }

            if (method == "sendMessage")
            {
                if (OverrideSendAsync is { } asyncOverride)
                {
                    await asyncOverride(call, cancellationToken);
                }

                if (OverrideSend?.Invoke(call) is { } overridden)
                {
                    return overridden;
                }
            }
            if (method == "editMessageText" && MissingMenu)
            {
                return Reply(HttpStatusCode.BadRequest, """
                    {"ok":false,"error_code":400,"description":"Bad Request: message to edit not found"}
                    """);
            }
            if (method == "editMessageText" && RejectNextEdit)
            {
                RejectNextEdit = false;
                return Reply(HttpStatusCode.TooManyRequests, """
                    {"ok":false,"error_code":429,"description":"Too Many Requests"}
                    """);
            }

            if (method == "editMessageText" && RejectRepeatedEdits)
            {
                if (body == lastEdit)
                {
                    return Reply(HttpStatusCode.BadRequest, """
                        {"ok":false,"error_code":400,"description":"Bad Request: message is not modified"}
                        """);
                }

                lastEdit = body;
            }

            if (method == "getUpdates" && ReturnStartFromPolling)
            {
                if (Interlocked.Increment(ref polls) == 1)
                {
                    return FirstPoll?.Invoke() ?? Reply(HttpStatusCode.OK, """
                        {"ok":true,"result":[{"update_id":1,"message":{"message_id":1,"chat":{"id":9000000001,"type":"private"},"date":1796634000,"text":"/start"}}]}
                        """);
                }

                SecondPoll.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return method switch
            {
                "getMe" => Reply(HttpStatusCode.OK, """
                    {"ok":true,"result":{"id":123,"is_bot":true,"first_name":"Promo","username":"PromoTestBot"}}
                    """),
                "sendMessage" or "editMessageText" => Reply(HttpStatusCode.OK, """
                    {"ok":true,"result":{"message_id":2,"chat":{"id":9000000001,"type":"private"},"date":1796634000}}
                    """),
                _ => Reply(HttpStatusCode.OK, """{"ok":true,"result":true}""")
            };
        }

        public static HttpResponseMessage Reply(HttpStatusCode status, string json) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

}
