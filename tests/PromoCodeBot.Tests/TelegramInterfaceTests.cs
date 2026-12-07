using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using PromoCodeBot.Catalog;
using PromoCodeBot.Game8;
using PromoCodeBot.Storage;
using PromoCodeBot.Telegram;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace PromoCodeBot.Tests;

public sealed class TelegramInterfaceTests : IDisposable
{
    private const long Owner = 9_000_000_001;
    private const long Other = 9_000_000_002;
    private static readonly PromoCodePair Pair = PromoCodePair.ZenlessZoneZeroGame8;
    private static readonly TimeZoneInfo Moscow = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");
    private static readonly DateOnly FirstDay = new(2026, 12, 7);
    private readonly string path = Path.Combine(Path.GetTempPath(), $"promocodebot-telegram-{Guid.NewGuid():N}", "bot.db");
    private readonly TestClock clock = new(new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeApi api = new();
    private readonly HttpClient http;
    private readonly ITelegramBotClient bot;
    private readonly TelegramUpdateHandler updates;
    private readonly PromoCodeStore store;

    public TelegramInterfaceTests()
    {
        var database = new SqliteDatabase(path);
        database.Initialize(Moscow, Pair);
        store = new PromoCodeStore(database, clock, Moscow);
        http = new HttpClient(api);
        bot = new TelegramBotClient("123456789:ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghi", http);
        updates = new TelegramUpdateHandler(bot, new TelegramMessages(bot), store, [Pair], Moscow);
    }

    [Fact]
    public async Task PrivateSignupWalksThroughTheMenuAndSendsOneWelcomeFromTheStoredQueue()
    {
        Apply(Code("ALPHA"), Code("BETA"), Expired());
        await Command("/start");
        Assert.Contains("subscribe", Buttons(api.Last("sendMessage")));
        await Command("/subscribe");
        Assert.Contains($"game:subscribe:{Pair.Id}", Buttons(api.Last("sendMessage")));
        await Callback($"game:subscribe:{Pair.Id}");
        Assert.Contains($"pair:subscribe:{Pair.Id}", Buttons(api.Last("editMessageText")));
        await Callback($"pair:subscribe:{Pair.Id}");
        Assert.Contains($"signup:{Pair.Id}:link", Buttons(api.Last("editMessageText")));
        await Callback($"signup:{Pair.Id}:link");
        Assert.Contains("Zenless Zone Zero × Game8", WebUtility.HtmlDecode(Text(api.Last("editMessageText"))));

        await Callback($"confirm:{Pair.Id}:link");
        var subscription = Assert.Single(store.GetSubscriptions(Owner));
        Assert.Equal(SubscriptionFormat.Link, subscription.Format);
        var welcome = Text(api.Last("sendMessage"));
        Assert.Contains("code=ALPHA", welcome);
        Assert.Contains("code=BETA", welcome);
        Assert.DoesNotContain("EXPIRED", welcome);
        Assert.Empty(store.GetDueImmediateDeliveries(10));

        var sends = api.Count("sendMessage");
        await Callback($"confirm:{Pair.Id}:text");
        Assert.Contains("уже оформлена", Text(api.Last("editMessageText")));
        Assert.Equal(sends, api.Count("sendMessage"));
        Assert.Equal(subscription, Assert.Single(store.GetSubscriptions(Owner)));
        Assert.Equal(5, api.Count("answerCallbackQuery"));
    }

    [Fact]
    public async Task WelcomeExplainsMissingAndSuccessfullyEmptyCatalogs()
    {
        await Callback($"confirm:{Pair.Id}:text");
        Assert.Contains("Жду первой проверки", Text(api.Last("editMessageText")));
        Apply();
        await Callback($"confirm:{Pair.Id}:text", chat: Other);
        Assert.Contains("Действующих кодов пока нет", Text(api.Last("editMessageText")));
        Assert.Equal(0, api.Count("sendMessage"));
    }

    [Fact]
    public async Task ChangingFormatAndUnsubscribingRequireTheCurrentOwnerAndEnrollment()
    {
        var subscription = store.Subscribe(Owner, Pair.Id, SubscriptionFormat.Link).Subscription;
        Apply(Code("ALPHA"));
        await Command("/subscriptions");
        Assert.Contains($"format:{Pair.Id}:{subscription.Id}", Buttons(api.Last("sendMessage")));

        await Callback($"delete:{Pair.Id}:{subscription.Id}", chat: Other);
        await Callback($"delete:{Pair.Id}:{subscription.Id}", sender: Other);
        await Callback($"set:unknown-source:{subscription.Id}:text");
        Assert.Equal(subscription, Assert.Single(store.GetSubscriptions(Owner)));
        Assert.Contains("личном чате", Text(api.Calls.First(call => call.Method == "answerCallbackQuery" &&
            call.Payload.TryGetProperty("text", out var response) && response.GetString()!.Contains("личном чате"))));

        await Callback($"format:{Pair.Id}:{subscription.Id}");
        Assert.Contains($"set:{Pair.Id}:{subscription.Id}:text", Buttons(api.Last("editMessageText")));
        await Callback($"set:{Pair.Id}:{subscription.Id}:text");
        Assert.Equal(SubscriptionFormat.Text, Assert.Single(store.GetSubscriptions(Owner)).Format);
        Assert.Single(store.GetDueImmediateDeliveries(10));
        await Command("/unsubscribe");
        Assert.Contains($"delete:{Pair.Id}:{subscription.Id}", Buttons(api.Last("sendMessage")));
        await Callback($"delete:{Pair.Id}:{subscription.Id}");
        Assert.Empty(store.GetSubscriptions(Owner));
        Assert.Empty(store.GetDueImmediateDeliveries(10));
        var replacement = store.Subscribe(Owner, Pair.Id, SubscriptionFormat.Link).Subscription;
        await Callback($"delete:{Pair.Id}:{subscription.Id}");
        Assert.Equal(replacement, Assert.Single(store.GetSubscriptions(Owner)));
    }

    [Fact]
    public async Task CatalogUsesTextWithoutSubscriptionAndSeparatesExpiredStreamCodes()
    {
        var code = Code("ALPHA") with
        {
            Region = "(Asia <Server>)",
            Rewards = [new PromoCodeReward("Energy & Power", 2, new Uri("https://game8.co/item?x=1&y=2"), null)]
        };
        Apply(code, Expired());
        await Command("/codes@AnotherBot");
        Assert.Empty(api.Calls);
        await Command("/codes@PromoTestBot");
        Assert.Contains($"game:codes:{Pair.Id}", Buttons(api.Last("sendMessage")));
        await Callback($"game:codes:{Pair.Id}");
        Assert.Contains($"pair:codes:{Pair.Id}", Buttons(api.Last("editMessageText")));
        await Callback($"pair:codes:{Pair.Id}");
        var html = Text(api.Last("editMessageText"));

        Assert.Contains("<code>ALPHA</code> (Asia &lt;Server&gt;)", html);
        Assert.Contains("https://game8.co/item?x=1&amp;y=2", html);
        Assert.Contains("Energy & Power ×2", WebUtility.HtmlDecode(html));
        Assert.Contains("<b>Истекли</b>\n<code>EXPIRED</code>", html);
        Assert.Contains("Game8 says &lt;expired&gt;.", html);
        Assert.DoesNotContain("redemption?code=", html);
        Assert.Contains("07.12.2026 12:00", html);
        Assert.Equal(0, api.Count("sendPhoto"));
    }

    [Fact]
    public async Task NewCodesKeepTheDiscoveryDateAndExplainWhenTheBatchExpires()
    {
        store.Subscribe(Owner, Pair.Id, SubscriptionFormat.Text);
        var stream = Code("STREAM") with
        {
            Sections = PromoCodeSection.Livestream,
            ExpiresAt = clock.Now.AddHours(1)
        };
        Apply(Code("ALPHA"), stream);
        clock.Now = clock.Now.AddHours(1);
        Assert.True(store.ApplySnapshot(Pair.Id, FirstDay.AddDays(1), 1, new PromoCodeSnapshot([stream], null)));

        await Command("/new");

        var text = Text(api.Last("sendMessage"));
        Assert.Contains("Подборка от 07.12.2026 12:00 Europe/Moscow утратила актуальность", text);
        Assert.DoesNotContain("ALPHA", text);
        Assert.DoesNotContain("STREAM", text);
    }

    [Fact]
    public async Task NotificationMenuOffersOnlyWholeHoursAndImmediateDelivery()
    {
        await Command("/notifications");
        var buttons = Buttons(api.Last("sendMessage"));
        Assert.Equal(24, buttons.Count(data => data?.StartsWith("hour:", StringComparison.Ordinal) == true && data != "hour:now"));
        Assert.Contains("hour:18", buttons);
        Assert.Contains("hour:now", buttons);
        await Callback("hour:18");
        await Callback("hour:18");
        Assert.Equal(18, store.GetNotificationHour(Owner));
        await Callback("hour:19:40");
        Assert.Equal(18, store.GetNotificationHour(Owner));
        await Callback("hour:now");
        Assert.Null(store.GetNotificationHour(Owner));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendsARealRewardIconUrlAndFallsBackToTextOnRejectedPhoto(bool rejected)
    {
        var html = await System.IO.File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "Game8", "zzz-codes.html"), TestContext.Current.CancellationToken);
        var rewardCode = new Game8PageParser().Parse(html, Pair.SourceUrl).Codes[0];
        Apply(rewardCode);
        api.RejectPhotos = rejected;

        await Callback($"confirm:{Pair.Id}:text");

        var photo = api.Last("sendPhoto");
        Assert.Equal(rewardCode.Rewards[0].ImageUrl!.AbsoluteUri, photo.Payload.GetProperty("photo").GetString());
        var caption = photo.Payload.GetProperty("caption").GetString()!;
        Assert.Contains("<code>3BRINGER1202</code>", caption);
        Assert.Contains("Polychrome ×120", WebUtility.HtmlDecode(caption));
        Assert.Equal(rejected ? 1 : 0, api.Count("sendMessage"));
        if (rejected)
        {
            Assert.Equal(caption, Text(api.Last("sendMessage")));
        }

        Assert.Empty(store.GetDueImmediateDeliveries(10));
    }

    [Fact]
    public async Task RepeatedCatalogButtonDoesNotSendTheSamePhotoAgain()
    {
        var reward = new PromoCodeReward("Polychrome", 120, null, new Uri("https://img.game8.co/icon.png"));
        Apply(Code("ALPHA") with { Rewards = [reward] });
        api.RejectRepeatedEdits = true;

        await Callback($"pair:codes:{Pair.Id}");
        await Callback($"pair:codes:{Pair.Id}");

        Assert.Equal(2, api.Count("answerCallbackQuery"));
        Assert.Equal(1, api.Count("sendPhoto"));
    }

    [Fact]
    public void CardsSplitLongHtmlWithCompleteTagsAndSkipPhotosWhenTheCaptionWouldBeTooLong()
    {
        var code = Code("ALPHA") with
        {
            Note = string.Concat(Enumerable.Repeat("<&🌟", 1500)),
            Rewards = [new PromoCodeReward("Polychrome", 120, null, new Uri("https://img.game8.co/icon.png"))]
        };

        var cards = TelegramCards.Render("Коды", Pair, SubscriptionFormat.Text, [code]);

        Assert.True(cards.Count > 1);
        Assert.All(cards, card =>
        {
            Assert.Null(card.PhotoUrl);
            var parsed = XElement.Parse($"<root>{card.Html}</root>");
            Assert.InRange(parsed.Value.Length, 1, 4096);
            Assert.DoesNotContain("�", parsed.Value);
        });
        var text = string.Concat(cards.Select(card => XElement.Parse($"<root>{card.Html}</root>").Value));
        Assert.EndsWith(code.Note, text);
    }

    [Fact]
    public async Task WorkerRegistersCommandsAndReceivesMessagesThroughLongPolling()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(10));
        api.ReturnStartFromPolling = true;
        using var worker = new TelegramWorker(bot, updates, clock, NullLogger<TelegramWorker>.Instance);
        await worker.StartAsync(cancellation.Token);
        try
        {
            await api.SecondPoll.Task.WaitAsync(cancellation.Token);
            var commands = api.Last("setMyCommands").Payload.GetProperty("commands").EnumerateArray()
                .Select(command => command.GetProperty("command").GetString());
            Assert.Equal(["start", "subscribe", "subscriptions", "unsubscribe", "codes", "new", "notifications"], commands);
            Assert.Equal("all_private_chats", api.Last("setMyCommands").Payload.GetProperty("scope").GetProperty("type").GetString());
            Assert.False(api.Last("deleteWebhook").Payload.TryGetProperty("drop_pending_updates", out var drop) && drop.GetBoolean());
            var allowed = api.Calls.First(call => call.Method == "getUpdates").Payload.GetProperty("allowed_updates").EnumerateArray()
                .Select(update => update.GetString());
            Assert.Equal(["message", "callback_query"], allowed);
            Assert.Contains("subscribe", Buttons(api.Last("sendMessage")));
        }
        finally
        {
            await worker.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    private Task Command(string text) => updates.HandleAsync(
        new Update { Message = new Message { Id = 1, Chat = new Chat { Id = Owner, Type = ChatType.Private }, Text = text } },
        "PromoTestBot", TestContext.Current.CancellationToken);

    private Task Callback(string data, long chat = Owner, long? sender = null) => updates.HandleAsync(
        new Update
        {
            CallbackQuery = new CallbackQuery
            {
                Id = "callback",
                Data = data,
                From = new User { Id = sender ?? chat, FirstName = "Test" },
                Message = new Message { Id = 2, Chat = new Chat { Id = chat, Type = ChatType.Private } }
            }
        }, "PromoTestBot", TestContext.Current.CancellationToken);

    private void Apply(params PromoCode[] codes) =>
        Assert.True(store.ApplySnapshot(Pair.Id, FirstDay, 1, new PromoCodeSnapshot(codes, null)));

    private static PromoCode Code(string value) =>
        new(value, value, null, [new PromoCodeReward("Polychrome", 120, null, null)], PromoCodeSection.Active, null, null, false);

    private static PromoCode Expired() =>
        Code("EXPIRED") with { Sections = PromoCodeSection.Livestream, DeclaredExpired = true, Note = "Game8 says <expired>." };

    private static string Text(ApiCall call) => call.Payload.GetProperty("text").GetString()!;

    private static string?[] Buttons(ApiCall call) =>
        call.Payload.GetProperty("reply_markup").GetProperty("inline_keyboard").EnumerateArray()
            .SelectMany(row => row.EnumerateArray()).Select(button => button.GetProperty("callback_data").GetString()).ToArray();

    public void Dispose()
    {
        http.Dispose();
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, ForeignKeys = true }.ToString());
        SqliteConnection.ClearPool(connection);
        System.IO.File.Delete(path);
        System.IO.File.Delete(path + "-wal");
        System.IO.File.Delete(path + "-shm");
        Directory.Delete(Path.GetDirectoryName(path)!);
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed record ApiCall(string Method, JsonElement Payload);

    private sealed class FakeApi : HttpMessageHandler
    {
        public ConcurrentQueue<ApiCall> Calls { get; } = new();
        public bool RejectPhotos { get; set; }
        public bool RejectRepeatedEdits { get; set; }
        public bool ReturnStartFromPolling { get; set; }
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
            Calls.Enqueue(new ApiCall(method, json.RootElement.Clone()));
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
                    return Reply(HttpStatusCode.OK, """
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
                "sendPhoto" when RejectPhotos => Reply(HttpStatusCode.BadRequest, """
                    {"ok":false,"error_code":400,"description":"Bad Request: failed to get HTTP URL content"}
                    """),
                "sendPhoto" or "sendMessage" or "editMessageText" => Reply(HttpStatusCode.OK, """
                    {"ok":true,"result":{"message_id":2,"chat":{"id":9000000001,"type":"private"},"date":1796634000}}
                    """),
                _ => Reply(HttpStatusCode.OK, """{"ok":true,"result":true}""")
            };
        }

        private static HttpResponseMessage Reply(HttpStatusCode status, string json) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
