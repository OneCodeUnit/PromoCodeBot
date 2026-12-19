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

public sealed class TelegramInterfaceTests : IDisposable
{
    private const string DatabaseKey = "promocodebot-telegram-test-key";
    private const long Owner = 9_000_000_001;
    private const long Other = 9_000_000_002;
    private static readonly PromoCodePair Pair = PromoCodePair.ZenlessZoneZeroGame8;
    private static readonly PromoCodePair PetitPlanet = PromoCodePair.PetitPlanetGame8;
    private static readonly PromoCodePair[] Pairs = [Pair, PetitPlanet];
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
        var database = new SqliteDatabase(path, DatabaseKey);
        database.Initialize(Moscow, Pairs);
        store = new PromoCodeStore(database, clock, Moscow);
        http = new HttpClient(api) { Timeout = TimeSpan.FromSeconds(110) };
        bot = new TelegramApiClient("123456789:ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghi", http);
        updates = new TelegramUpdateHandler(bot, new TelegramMessages(bot), store, Pairs, Moscow);
    }

    [Fact]
    public async Task GenshinAllCodesLinksActiveCodesEvenWithTextSubscription()
    {
        var pair = PromoCodePair.GenshinImpactGame8;
        new SqliteDatabase(path, DatabaseKey).Initialize(Moscow, pair);
        var handler = new TelegramUpdateHandler(bot, new TelegramMessages(bot), store, [Pair, pair], Moscow);
        Assert.True(store.ApplySnapshot(pair.Id, FirstDay, 1, new PromoCodeSnapshot([Code("GENSHINGIFT")], null)));
        store.Subscribe(Owner, pair.Id, SubscriptionFormat.Text);

        await Callback("codes", handler: handler);
        await Callback(ButtonData(api.Last("editMessageText"), "Genshin Impact × Game8"), handler: handler);

        var html = Text(api.Last("editMessageText"));
        Assert.Contains("<a href=\"https://genshin.hoyoverse.com/ru/gift?code=GENSHINGIFT\">GENSHINGIFT</a>", html);
        Assert.Equal(SubscriptionFormat.Text, Assert.Single(store.GetSubscriptions(Owner)).Format);
    }

    [Fact]
    public async Task OneGameCanHaveTwoSourcesWithIndependentTelegramSubscriptions()
    {
        var other = Pair with
        {
            Id = "zzz-source2",
            SourceId = "source2",
            SourceName = "Second source",
            SourceUrl = new Uri("https://source.example/zzz")
        };
        new SqliteDatabase(path, DatabaseKey).Initialize(Moscow, other);
        var pairs = new[] { Pair, PetitPlanet, other };
        var messages = new TelegramMessages(bot);
        var handler = new TelegramUpdateHandler(bot, messages, store, pairs, Moscow);
        Apply(Code("SAME"));
        (string Name, string Label)[] rewards =
        [
            ("Polychrome", "🌈 Полихромы"),
            ("Denny", "🪙 Денни"),
            ("Official Investigator Log", "📘 Журнал специалиста"),
            ("Senior Investigator Log", "📕 Журнал эксперта"),
            ("W-Engine Energy Module", "🔋 Энергомодуль амплификатора"),
            ("W-Engine Power Supply", "🔌 Источник питания амплификатора"),
            ("Concentrated Cooling Fluid", "🧊 Концентрированный хладагент"),
            ("Energy Transfer Fluid", "💧 Жидкий проводник"),
            ("Bangboo System Widget", "🤖 Виджет системы банбу"),
            ("Bangboo Algorithm Module", "💾 Алгоритмический модуль банбу"),
            ("Ether Plating Agent", "✨ Эфирное покрытие"),
            ("Crystallized Plating Agent", "💎 Кристаллическое покрытие")
        ];
        var sourceCode = Code("SAME") with
        {
            SourceDateAdded = "12-08",
            Rewards = rewards.Select(reward => new PromoCodeReward(reward.Name, 10, null)).ToArray()
        };
        Assert.True(store.ApplySnapshot(other.Id, FirstDay, 1, new PromoCodeSnapshot([sourceCode], null)));

        foreach (var (label, action) in new[] { ("Новые", "new"), ("Подписаться", "subscribe"), ("Все коды", "codes") })
        {
            await Callback("menu", handler: handler);
            await Callback(ButtonData(api.Last("editMessageText"), label), handler: handler);
            var selection = api.Last("editMessageText");
            Assert.Equal<string?>(
                [$"pair:{action}:{Pair.Id}", $"pair:{action}:{PetitPlanet.Id}", $"pair:{action}:{other.Id}", "menu"],
                Buttons(selection).AsEnumerable());
            await Callback(ButtonData(selection, "Zenless Zone Zero × Second source"), handler: handler);
            Assert.Contains("Second source", Text(api.Last("editMessageText")));
            await Callback($"game:{action}:{Pair.Id}", handler: handler);
            Assert.Equal(Buttons(selection), Buttons(api.Last("editMessageText")));
        }

        foreach (var (source, format) in new[] { (Pair, "Текст"), (other, "Ссылка") })
        {
            await Callback("subscribe", handler: handler);
            await Callback(ButtonData(api.Last("editMessageText"), $"{source.GameName} × {source.SourceName}"), handler: handler);
            await Callback(ButtonData(api.Last("editMessageText"), format), handler: handler);
            await Callback(ButtonData(api.Last("editMessageText"), "Подтвердить"), handler: handler);
        }

        using var delivery = new TelegramDeliveryWorker(store, new HourlyNotificationQueue(store, clock, Moscow),
            messages, pairs, clock, NullLogger<TelegramDeliveryWorker>.Instance);
        await DrainDeliveriesAsync(delivery, TestContext.Current.CancellationToken);

        var welcomes = api.Calls.Where(call => call.Method == "sendMessage").Select(Text).ToArray();
        Assert.Equal(2, welcomes.Length);
        var game8 = Assert.Single(welcomes, card => card.Contains("Game8", StringComparison.Ordinal));
        var second = Assert.Single(welcomes, card => card.Contains("Second source", StringComparison.Ordinal));
        Assert.Contains("<code>SAME</code>", game8);
        Assert.Contains("🌈 Полихромы ×120", WebUtility.HtmlDecode(game8));
        var markup = XElement.Parse($"<root>{second}</root>");
        Assert.Equal(other.GetRedemptionUrl("SAME").AbsoluteUri, Assert.Single(markup.Elements("a")).Attribute("href")?.Value);
        Assert.All(rewards, reward => Assert.Contains($"{reward.Label} ×10", markup.Value));
        Assert.Contains("\nДобавлен на Second source 8 декабря\n", second);
    }

    [Fact]
    public async Task BothGamesHaveIndependentTelegramSubscriptionsAndDelivery()
    {
        var token = TestContext.Current.CancellationToken;
        var planetCode = Code("PLANET") with { SourceDateAdded = "12-08" };
        Apply(Code("ZZZCODE"));
        Assert.True(store.ApplySnapshot(PetitPlanet.Id, FirstDay, 1, new PromoCodeSnapshot([planetCode], null)));

        foreach (var (pair, format) in new[] { (Pair, "Текст"), (PetitPlanet, "Ссылка") })
        {
            await Command("/subscribe");
            Assert.Contains($"pair:subscribe:{Pair.Id}", Buttons(api.Last("sendMessage")));
            Assert.Contains($"pair:subscribe:{PetitPlanet.Id}", Buttons(api.Last("sendMessage")));
            await Callback(ButtonData(api.Last("sendMessage"), $"{pair.GameName} × {pair.SourceName}"));
            await Callback(ButtonData(api.Last("editMessageText"), format));
            await Callback(ButtonData(api.Last("editMessageText"), "Подтвердить"));
        }

        await Callback($"confirm:{Pair.Id}:text", chat: Other);
        using var delivery = CreateDeliveryWorker();
        var welcomeStart = api.Calls.Count;
        await DrainDeliveriesAsync(delivery, token);
        var welcomes = api.Calls.Skip(welcomeStart).Where(call => call.Method == "sendMessage").ToArray();
        Assert.Equal(3, welcomes.Length);
        var planetWelcome = Assert.Single(welcomes, call => Text(call).Contains("Petit Planet"));
        Assert.Equal(Owner, ChatId(planetWelcome));
        Assert.Contains("https://planet.hoyoverse.com/ru-ru/redeem?code=PLANET", Text(planetWelcome));
        Assert.Contains(DatedLine("8 декабря"), Text(planetWelcome));
        var zzzWelcomes = welcomes.Where(call => Text(call).Contains("Zenless Zone Zero")).ToArray();
        Assert.Equal(new[] { Owner, Other }, zzzWelcomes.Select(ChatId).Order());
        Assert.All(zzzWelcomes, call =>
        {
            Assert.Contains("<code>ZZZCODE</code>", Text(call));
            Assert.DoesNotContain("Добавлен на Game8", Text(call));
        });

        await Command("/subscriptions");
        var subscriptions = api.Last("sendMessage");
        Assert.Contains("Zenless Zone Zero", Text(subscriptions));
        Assert.Contains("Petit Planet", Text(subscriptions));
        var formatButton = ButtonData(subscriptions, "Petit Planet × Game8");
        await Callback(formatButton);
        await Callback(ButtonData(api.Last("editMessageText"), "Текст"));

        foreach (var command in new[] { "codes", "new" })
        {
            await Command($"/{command}");
            await Callback(ButtonData(api.Last("sendMessage"), "Petit Planet × Game8"));
            var card = api.Last("editMessageText");
            Assert.Contains("Petit Planet", Text(card));
            Assert.Contains("<code>PLANET</code>", Text(card));
            Assert.Contains(DatedLine("8 декабря"), Text(card));
        }

        await Callback("hour:18:subscriptions");
        Assert.True(store.ApplySnapshot(PetitPlanet.Id, FirstDay.AddDays(1), 1, new PromoCodeSnapshot([planetCode], null)));
        Assert.Empty(store.GetDueHourlyDeliveries(clock.Now.AddDays(1)));
        Assert.Empty(store.GetDueImmediateDeliveries(10));

        await Command("/unsubscribe");
        await Callback(ButtonData(api.Last("sendMessage"), "Petit Planet × Game8"));
        await Callback(ButtonData(api.Last("editMessageText"), "Отписаться"));
        Assert.Equal(Pair.Id, Assert.Single(store.GetSubscriptions(Owner)).PairId);
        Assert.Equal(18, store.GetNotificationHour(Owner));

        Assert.True(store.ApplySnapshot(Pair.Id, FirstDay.AddDays(1), 1, new PromoCodeSnapshot([Code("ZZZNEW")], null)));
        var groups = store.GetDueHourlyDeliveries(clock.Now.AddDays(1));
        var ownerGroup = Assert.Single(groups);
        Assert.Equal(Owner, ownerGroup.Subscription.ChatId);
        Assert.Equal(Pair.Id, ownerGroup.Subscription.PairId);
        clock.Now = clock.Now.AddDays(1);
        await delivery.PlanHourlyGroupAsync(ownerGroup, token);
        var newStart = api.Calls.Count;
        await DrainDeliveriesAsync(delivery, token);
        var sent = api.Calls.Skip(newStart).Where(call => call.Method == "sendMessage").ToArray();
        Assert.Equal(new[] { Owner, Other }, sent.Select(ChatId).Order());
        Assert.All(sent, call => Assert.Contains("<code>ZZZNEW</code>", Text(call)));

        Assert.All(api.Calls.Where(call => call.Payload.TryGetProperty("reply_markup", out _))
            .SelectMany(Buttons), data => Assert.InRange(Encoding.UTF8.GetByteCount(Assert.IsType<string>(data)), 1, 64));
    }

    [Fact]
    public async Task RegisteredServicesDeliverAcrossGame8PairsAndKeepThePetitPlanetBatchAfterRestart()
    {
        const string newCode = "PTPLNEW2026";
        const string newRow = """
            <tr>
                <td><input class="a-clipboard__textInput" value="PTPLNEW2026"><b>Date Added</b>: 12/9</td>
                <td><div class="align"><img data-src="/quartz.png">Quartz x3</div></td>
            </tr>
            """;
        var token = TestContext.Current.CancellationToken;
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Game8");
        var genshin = PromoCodePair.GenshinImpactGame8;
        var starRail = PromoCodePair.HonkaiStarRailGame8;
        var pairFixtures = new (PromoCodePair Pair, string Fixture)[]
        {
            (Pair, "zzz-codes.html"),
            (PetitPlanet, "petit-planet-codes.html"),
            (genshin, "genshin-impact-codes.html"),
            (starRail, "honkai-star-rail-codes.html")
        };
        var expectedRequests = pairFixtures.Select(item => item.Pair.SourceUrl).ToArray();
        var pages = new Dictionary<Uri, string>();
        foreach (var (pair, fixture) in pairFixtures)
        {
            pages.Add(pair.SourceUrl, await System.IO.File.ReadAllTextAsync(Path.Combine(fixtures, fixture), token));
        }

        var planetHtml = pages[PetitPlanet.SourceUrl];
        var requested = new List<Uri>();
        var acceptancePath = Path.ChangeExtension(path, "acceptance.db");
        var keyFile = Path.Combine(Path.GetDirectoryName(path)!, "test-database-key");
        await System.IO.File.WriteAllTextAsync(keyFile, DatabaseKey, token);

        try
        {
            long batchId;
            DateTimeOffset lastSuccess;
            using (var host = BuildHost())
            {
                var services = host.Services;
                var work = services.GetServices<IHostedService>().OfType<Worker>().Single();
                var delivery = services.GetServices<IHostedService>().OfType<TelegramDeliveryWorker>().Single();
                var handler = services.GetRequiredService<TelegramUpdateHandler>();
                var catalog = services.GetRequiredService<PromoCodeStore>();

                await work.RunDueChecksAsync(token);
                Assert.Equal(expectedRequests, requested);
                var planetCodes = catalog.GetCatalog(PetitPlanet.Id).ActiveCodes;
                Assert.Equal(14, planetCodes.Count);
                Assert.Equal(7, catalog.GetCatalog(Pair.Id).ActiveCodes.Count);
                Assert.Equal(5, catalog.GetCatalog(genshin.Id).ActiveCodes.Count);
                Assert.Equal(7, catalog.GetCatalog(starRail.Id).ActiveCodes.Count);
                await UseButtonAsync(handler, Owner, $"confirm:{Pair.Id}:text");
                await UseButtonAsync(handler, Owner, $"confirm:{PetitPlanet.Id}:link");
                await UseButtonAsync(handler, Other, $"confirm:{Pair.Id}:text");
                foreach (var (chat, pair) in new[] { (Owner, genshin), (Other, starRail) })
                {
                    await UseButtonAsync(handler, chat, $"pair:codes:{pair.Id}");
                    var html = Text(api.Last("editMessageText"));
                    foreach (var active in catalog.GetCatalog(pair.Id).ActiveCodes)
                    {
                        Assert.Contains($"<a href=\"{pair.GetRedemptionUrl(active.Code)}\">{active.Code}</a>", html);
                    }
                    await UseButtonAsync(handler, chat, "subscribe");
                    await UseButtonAsync(handler, chat, ButtonData(api.Last("editMessageText"), $"{pair.GameName} × Game8"));
                    await UseButtonAsync(handler, chat, ButtonData(api.Last("editMessageText"), "Ссылка"));
                    await UseButtonAsync(handler, chat, ButtonData(api.Last("editMessageText"), "Подтвердить"));
                }

                await DrainDeliveriesAsync(delivery, token);
                Assert.Equal(5, api.Count("sendMessage"));
                var genshinWelcome = MessageFor(genshin);
                Assert.Equal(Owner, ChatId(genshinWelcome));
                Assert.Contains("<a href=\"https://genshin.hoyoverse.com/ru/gift?code=BDDXLL2RKD9S\">BDDXLL2RKD9S</a>", Text(genshinWelcome));
                Assert.DoesNotContain("game8.co", Text(genshinWelcome));
                Assert.Contains("🌟 Камень Истока ×60", WebUtility.HtmlDecode(Text(genshinWelcome)));
                Assert.DoesNotContain("THEWORLDSHELOVES", Text(genshinWelcome));
                var starRailWelcome = MessageFor(starRail);
                Assert.Equal(Other, ChatId(starRailWelcome));
                Assert.Contains("<a href=\"https://hsr.hoyoverse.com/gift?code=AeonAha\">AeonAha</a>", Text(starRailWelcome));
                Assert.DoesNotContain("game8.co", Text(starRailWelcome));
                Assert.Contains("💎 Звёздный нефрит ×50", WebUtility.HtmlDecode(Text(starRailWelcome)));
                var planetWelcome = Assert.Single(api.Calls, call => call.Method == "sendMessage" && Text(call).Contains("Petit Planet"));
                var welcomeText = WebUtility.HtmlDecode(Text(planetWelcome));
                var secondSource = PetitPlanet with { Id = "petit-planet-source2", SourceId = "source2", SourceName = "Second source" };
                var secondSourceCards = TelegramCards.Render(secondSource.SourceName, secondSource, SubscriptionFormat.Text, planetCodes);
                var secondSourceText = WebUtility.HtmlDecode(string.Join("\n", secondSourceCards));
                string[] rewardLabels =
                [
                    "💎 Кварц", "🪙 Монетка", "🐚 Ракушка", "🪓 Щепка", "🪨 Камень", "⛏️ Железная жеода",
                    "🪵 Бревно", "🔥 Огнедерево", "📯 Морской рожок", "🌱 Росток Луки", "🎺 Чудесный морской рожок"
                ];
                Assert.All(rewardLabels, label =>
                {
                    Assert.Contains($"{label} ×", welcomeText);
                    Assert.Contains($"{label} ×", secondSourceText);
                });

                clock.Now = clock.Now.AddDays(1);
                pages[PetitPlanet.SourceUrl] = planetHtml.Insert(planetHtml.IndexOf("</table>", StringComparison.Ordinal), newRow);
                pages[genshin.SourceUrl] = pages[genshin.SourceUrl].Replace("BDDXLL2RKD9S", "GENSHINNEW2026", StringComparison.Ordinal);
                pages[starRail.SourceUrl] = pages[starRail.SourceUrl].Replace("AeonAha", "StarRailNew2026", StringComparison.Ordinal);
                await work.RunDueChecksAsync(token);
                await DrainDeliveriesAsync(delivery, token);

                var genshinNotice = MessageFor(genshin, skip: 5);
                Assert.Equal(Owner, ChatId(genshinNotice));
                Assert.Contains("https://genshin.hoyoverse.com/ru/gift?code=GENSHINNEW2026", Text(genshinNotice));
                var starRailNotice = MessageFor(starRail, skip: 5);
                Assert.Equal(Other, ChatId(starRailNotice));
                Assert.Contains("https://hsr.hoyoverse.com/gift?code=StarRailNew2026", Text(starRailNotice));
                var notice = MessageFor(PetitPlanet, skip: 5);
                Assert.Equal(Owner, ChatId(notice));
                Assert.Contains("Petit Planet × Game8 — новые коды", WebUtility.HtmlDecode(Text(notice)));
                Assert.Contains("💎 Кварц ×3", WebUtility.HtmlDecode(Text(notice)));
                Assert.Contains($"https://planet.hoyoverse.com/ru-ru/redeem?code={newCode}", Text(notice));
                Assert.Contains(DatedLine("9 декабря"), Text(notice));
                Assert.DoesNotContain("PTPL1204LIFE3", Text(notice));
                var batch = Assert.IsType<BatchView>(catalog.GetLatestBatch(PetitPlanet.Id));
                batchId = batch.Id;
                Assert.Equal(newCode, Assert.Single(batch.ActiveCodes).Key);
                lastSuccess = Assert.IsType<DateTimeOffset>(catalog.GetCatalog(PetitPlanet.Id).LastSuccessfulAt);

                clock.Now = clock.Now.AddDays(1);
                pages[PetitPlanet.SourceUrl] = "<html><title>Incomplete response</title></html>";
                Assert.Equal(clock.Now.AddHours(1), await work.RunDueChecksAsync(token));
                await DrainDeliveriesAsync(delivery, token);
                Assert.Equal(CheckResult.Retry, catalog.GetLatestCheck(PetitPlanet.Id)?.Result);
                Assert.Equal(CheckResult.Succeeded, catalog.GetLatestCheck(Pair.Id)?.Result);
                Assert.Equal(lastSuccess, catalog.GetCatalog(PetitPlanet.Id).LastSuccessfulAt);
                Assert.Equal(batchId, catalog.GetLatestBatch(PetitPlanet.Id)?.Id);
                Assert.Equal(8, api.Count("sendMessage"));
            }

            using var connection = new SqliteDatabase(acceptancePath, DatabaseKey).CreateConnection();
            SqliteConnection.ClearPool(connection);
            using var restarted = BuildHost();
            var reopenedCatalog = restarted.Services.GetRequiredService<PromoCodeStore>();
            Assert.Equal(15, reopenedCatalog.GetCatalog(PetitPlanet.Id).ActiveCodes.Count);
            Assert.Equal(lastSuccess, reopenedCatalog.GetCatalog(PetitPlanet.Id).LastSuccessfulAt);
            Assert.Equal(batchId, reopenedCatalog.GetLatestBatch(PetitPlanet.Id)?.Id);
            Assert.Equal("12-09", Assert.Single(reopenedCatalog.GetLatestBatch(PetitPlanet.Id)!.ActiveCodes).SourceDateAdded);
            var reopenedWorker = restarted.Services.GetServices<IHostedService>().OfType<Worker>().Single();
            Assert.Equal(clock.Now.AddHours(1), await reopenedWorker.RunDueChecksAsync(token));
            Assert.Equal(Enumerable.Repeat(expectedRequests, 3).SelectMany(urls => urls), requested);

            var reopenedHandler = restarted.Services.GetRequiredService<TelegramUpdateHandler>();
            await UseButtonAsync(reopenedHandler, Owner, "new");
            await UseButtonAsync(reopenedHandler, Owner, ButtonData(api.Last("editMessageText"), "Petit Planet × Game8"));
            var card = Text(api.Last("editMessageText"));
            Assert.Contains(newCode, card);
            Assert.Contains(DatedLine("9 декабря"), card);
        }
        finally
        {
            using var connection = new SqliteDatabase(acceptancePath, DatabaseKey).CreateConnection();
            SqliteConnection.ClearPool(connection);
            foreach (var file in new[] { keyFile, acceptancePath, acceptancePath + "-wal", acceptancePath + "-shm" })
            {
                System.IO.File.Delete(file);
            }
        }

        ApiCall MessageFor(PromoCodePair pair, int skip = 0) => Assert.Single(
            api.Calls.Where(call => call.Method == "sendMessage").Skip(skip),
            call => Text(call).Contains(pair.GameName, StringComparison.Ordinal));

        IHost BuildHost()
        {
            var builder = BotHost.CreateBuilder(
            [
                $"--Storage:DatabaseKeyFile={keyFile}", $"--Storage:DatabasePath={acceptancePath}",
                "--Schedule:CheckTime=09:00", "--Schedule:TimeZone=Europe/Moscow",
                "--Telegram:Token=123456789:ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghi"
            ]);
            builder.Services.AddSingleton<TimeProvider>(clock);
            builder.Services.AddHttpClient(nameof(Game8PageClient))
                .ConfigurePrimaryHttpMessageHandler(() => new FixtureHttpHandler(pages, requested));
            builder.Services.AddHttpClient("Telegram").ConfigurePrimaryHttpMessageHandler(() => api);
            var host = builder.Build();
            BotHost.Initialize(host);
            return host;
        }

        Task UseButtonAsync(TelegramUpdateHandler handler, long chat, string data) => handler.HandleAsync(new Update
        {
            CallbackQuery = new CallbackQuery
            {
                Id = "acceptance-callback",
                Data = data,
                From = new User { Id = chat, FirstName = "Test" },
                Message = new Message { Id = 2, Chat = new Chat { Id = chat, Type = ChatType.Private } }
            }
        }, "PromoTestBot", token);
    }

    [Fact]
    public async Task LogsDeliveryWithoutChatIdOrPromoCode()
    {
        Apply(Code("PRIVATECODE"));
        await Callback($"confirm:{Pair.Id}:text");
        var logger = new TestLogger<TelegramDeliveryWorker>();
        using var delivery = new TelegramDeliveryWorker(store, new HourlyNotificationQueue(store, clock, Moscow),
            new TelegramMessages(bot), [Pair], clock, logger);
        await delivery.RunOneAsync(TestContext.Current.CancellationToken);

        var message = Assert.Single(logger.Messages);
        Assert.Contains("Telegram sent promo code notification", message);
        Assert.DoesNotContain(FormattableString.Invariant($"{Owner}"), message);
        Assert.DoesNotContain("PRIVATECODE", message);
    }

    [Fact]
    public async Task PrivateSignupWalksThroughTheMenuAndSendsOneWelcomeFromTheStoredQueue()
    {
        Apply(Code("ALPHA"), Code("BETA"), Expired());
        await Command("/start");
        Assert.Contains("subscribe", Buttons(api.Last("sendMessage")));
        await Command("/subscribe");
        Assert.Equal($"pair:subscribe:{Pair.Id}", ButtonData(api.Last("sendMessage"), "Zenless Zone Zero × Game8"));
        await Callback(ButtonData(api.Last("sendMessage"), "Zenless Zone Zero × Game8"));
        Assert.Contains($"signup:{Pair.Id}:link", Buttons(api.Last("editMessageText")));
        await Callback($"signup:{Pair.Id}:link");
        Assert.Contains("Zenless Zone Zero × Game8", WebUtility.HtmlDecode(Text(api.Last("editMessageText"))));

        await Callback($"confirm:{Pair.Id}:link");
        var subscription = Assert.Single(store.GetSubscriptions(Owner));
        Assert.Equal(SubscriptionFormat.Link, subscription.Format);
        using var delivery = CreateDeliveryWorker();
        await delivery.RunOneAsync(TestContext.Current.CancellationToken);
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
        Assert.Equal(4, api.Count("answerCallbackQuery"));
    }

    [Theory]
    [InlineData("/subscribe")]
    [InlineData("/subscriptions")]
    public async Task SignupBackReturnsThroughEachStepAndCancelLeavesNoSubscription(string entry)
    {
        await Command(entry);
        var fromSubscriptions = entry == "/subscriptions";
        var action = fromSubscriptions ? "subscribe-list" : "subscribe";
        var parent = fromSubscriptions ? "subscriptions" : "menu";
        if (fromSubscriptions)
        {
            await Callback(ButtonData(api.Last("sendMessage"), "Подписаться"));
        }

        await Callback($"pair:{action}:{Pair.Id}");
        var pick = ButtonData(api.Last("editMessageText"), "Ссылка");
        await Callback(pick);
        Assert.Equal($"pair:{action}:{Pair.Id}", ButtonData(api.Last("editMessageText"), "Назад"));
        await Callback(ButtonData(api.Last("editMessageText"), "Назад"));
        Assert.Equal(action, ButtonData(api.Last("editMessageText"), "Назад"));
        await Callback(ButtonData(api.Last("editMessageText"), "Назад"));
        Assert.Equal(parent, ButtonData(api.Last("editMessageText"), "Назад"));
        Assert.Equal($"pair:{action}:{PetitPlanet.Id}", ButtonData(api.Last("editMessageText"), "Petit Planet × Game8"));

        await Callback($"pair:{action}:{Pair.Id}");
        await Callback(pick);
        Assert.Equal(parent, ButtonData(api.Last("editMessageText"), "Отмена"));
        await Callback(ButtonData(api.Last("editMessageText"), "Отмена"));
        Assert.Empty(store.GetSubscriptions(Owner));
        Assert.Empty(store.GetDueImmediateDeliveries(10));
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
        await Callback($"confirm-delete:{Pair.Id}:{subscription.Id}", chat: Other);
        await Callback($"set:unknown-source:{subscription.Id}:text");
        Assert.Equal(subscription, Assert.Single(store.GetSubscriptions(Owner)));
        Assert.Contains("личном чате", Text(api.Calls.First(call => call.Method == "answerCallbackQuery" &&
            call.Payload.TryGetProperty("text", out var response) && response.GetString()!.Contains("личном чате"))));

        await Callback($"format:{Pair.Id}:{subscription.Id}");
        Assert.Contains($"set:{Pair.Id}:{subscription.Id}:text", Buttons(api.Last("editMessageText")));
        await Callback(ButtonData(api.Last("editMessageText"), "Назад"));
        Assert.Equal(subscription, Assert.Single(store.GetSubscriptions(Owner)));
        await Callback($"format:{Pair.Id}:{subscription.Id}");
        await Callback($"set:{Pair.Id}:{subscription.Id}:text");
        Assert.Equal(SubscriptionFormat.Text, Assert.Single(store.GetSubscriptions(Owner)).Format);
        Assert.Single(store.GetDueImmediateDeliveries(10));
        await Command("/unsubscribe");
        Assert.Contains($"delete-list:{Pair.Id}:{subscription.Id}", Buttons(api.Last("sendMessage")));
        await Callback($"delete-list:{Pair.Id}:{subscription.Id}");
        Assert.Equal("unsubscribe", ButtonData(api.Last("editMessageText"), "Назад"));
        await Callback(ButtonData(api.Last("editMessageText"), "Назад"));
        Assert.Single(store.GetSubscriptions(Owner));
        Assert.Single(store.GetDueImmediateDeliveries(10));
        await Callback($"delete-list:{Pair.Id}:{subscription.Id}");
        await Callback(ButtonData(api.Last("editMessageText"), "Отписаться"));
        Assert.Empty(store.GetSubscriptions(Owner));
        Assert.Empty(store.GetDueImmediateDeliveries(10));
        var replacement = store.Subscribe(Owner, Pair.Id, SubscriptionFormat.Link).Subscription;
        await Callback($"confirm-delete:{Pair.Id}:{subscription.Id}");
        Assert.Equal(replacement, Assert.Single(store.GetSubscriptions(Owner)));
    }

    [Fact]
    public async Task UnsubscribeCanEraseChatDataWithoutRestoringItAfterAnInFlightDelivery()
    {
        Apply(Code("ALPHA"));
        store.Subscribe(Owner, Pair.Id, SubscriptionFormat.Link);
        var otherSubscription = store.Subscribe(Other, Pair.Id, SubscriptionFormat.Text).Subscription;
        store.SetNotificationHour(Owner, 18);
        store.SetNotificationHour(Other, 20);
        var job = store.GetDueImmediateDeliveries(10).Single(delivery => delivery.Subscription.ChatId == Owner);
        store.PlanDelivery([job], (kind, items) => TelegramCards.Plan(Pair, kind, items));
        var part = Assert.IsType<DeliveryPart>(store.GetDeliveryPart(store.GetNextDeliveryPlan()!.Id));
        store.RetryDeliveryPart(part, clock.Now, clock.Now);

        await Command("/unsubscribe");
        var delete = ButtonData(api.Last("sendMessage"), "Удалить данные из базы бота");
        await Callback(delete);
        var confirmation = api.Last("editMessageText");
        var confirm = ButtonData(confirmation, "Удалить данные");
        var markup = new InlineKeyboardMarkup([[InlineKeyboardButton.WithCallbackData("Удалить данные", confirm)]]);
        await Callback(ButtonData(confirmation, "Отмена"));
        await Callback(confirm);
        await Callback(confirm, sender: Other, markup: markup);
        Assert.Single(store.GetSubscriptions(Owner));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var sendStarted = new TaskCompletionSource<ApiCall>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.OverrideSendAsync = async (call, token) =>
        {
            if (Text(call).Contains("code=ALPHA", StringComparison.Ordinal))
            {
                sendStarted.SetResult(call);
                await finishSend.Task.WaitAsync(token);
            }
        };
        using var worker = CreateDeliveryWorker();
        var sending = worker.RunOneAsync(timeout.Token);
        try
        {
            var call = await sendStarted.Task.WaitAsync(timeout.Token);
            Assert.Equal(Owner, ChatId(call));

            await Callback(delete);
            await Callback(confirm, markup: markup);
            Assert.Contains("Ваши данные удалены", Text(api.Last("editMessageText")));
            Assert.False(sending.IsCompleted);
        }
        finally
        {
            finishSend.SetResult();
            await sending;
        }

        Assert.False(store.BlockDeliveries(part.Subscription));

        var reopened = ReopenStore();
        Assert.Empty(reopened.GetSubscriptions(Owner));
        Assert.Null(reopened.GetNotificationHour(Owner));
        Assert.Null(reopened.GetDeliveryPart(part.PlanId));
        Assert.Equal(otherSubscription, Assert.Single(reopened.GetSubscriptions(Other)));
        Assert.Equal(20, reopened.GetNotificationHour(Other));
        var otherPlan = Assert.IsType<DeliverySlot>(reopened.GetNextDeliveryPlan());
        Assert.Equal(otherSubscription, reopened.GetDeliveryPart(otherPlan.Id)?.Subscription);
        Assert.Empty(reopened.GetDueImmediateDeliveries(10));

        using var connection = new SqliteDatabase(path, DatabaseKey).Open();
        using var state = connection.CreateCommand();
        state.CommandText = "SELECT COUNT(*) FROM delivery_chat_state WHERE chat_id = $chat;";
        state.Parameters.AddWithValue("$chat", Owner);
        Assert.Equal(0L, state.ExecuteScalar());
    }

    [Fact]
    public async Task UnsubscribeOffersDataDeletionEvenWithoutActiveSubscriptions()
    {
        store.SetNotificationHour(Owner, 18);
        await Command("/unsubscribe");
        Assert.Contains("Активных подписок пока нет", Text(api.Last("sendMessage")));
        await Callback(ButtonData(api.Last("sendMessage"), "Удалить данные из базы бота"));
        Assert.Contains("Записи в логах сохранятся", Text(api.Last("editMessageText")));
    }

    [Fact]
    public async Task CatalogUsesTextWithoutSubscriptionAndSeparatesExpiredStreamCodes()
    {
        var code = Code("ALPHA") with
        {
            Region = "(Asia <Server>)",
            Rewards = [new PromoCodeReward("Energy & Power", 2, null)]
        };
        Apply(code, Expired());
        await Command("/codes@AnotherBot");
        Assert.Empty(api.Calls);
        await Command("/codes@PromoTestBot");
        Assert.Equal($"pair:codes:{Pair.Id}", ButtonData(api.Last("sendMessage"), "Zenless Zone Zero × Game8"));
        await Callback(ButtonData(api.Last("sendMessage"), "Zenless Zone Zero × Game8"));
        var html = Text(api.Last("editMessageText"));

        Assert.Contains("<code>ALPHA</code> (Asia &lt;Server&gt;)", html);
        Assert.DoesNotContain("https://game8.co/item", html);
        Assert.Contains("🎁 Energy & Power ×2", WebUtility.HtmlDecode(html));
        Assert.Contains("<b>Истекли</b>\n<code>EXPIRED</code>", html);
        Assert.Contains("Game8 says &lt;expired&gt;.", html);
        Assert.DoesNotContain("redemption?code=", html);
        Assert.Contains("07.12.2026 12:00", html);
        Assert.Equal(0, api.Count("sendPhoto"));
        Assert.Equal("menu", ButtonData(api.Last("editMessageText"), "В главное меню"));
        await Callback(ButtonData(api.Last("editMessageText"), "В главное меню"));
        Assert.Equal("codes", ButtonData(api.Last("editMessageText"), "Все коды"));
    }

    [Theory]
    [InlineData("codes", "Действующих кодов нет.")]
    [InlineData("new", "Новых подборок пока нет.")]
    public async Task ManualCatalogDistinguishesWaitingFromAnEmptySuccessfulCheck(string command, string emptyMessage)
    {
        var backLabel = command == "codes" ? "В главное меню" : "Назад";
        var back = command == "codes" ? "menu" : command;
        await OpenCatalogAsync();
        var waiting = api.Last("editMessageText");
        Assert.Contains("Жду первой проверки источника.", Text(waiting));
        Assert.Equal(back, ButtonData(waiting, backLabel));

        Apply();
        await OpenCatalogAsync();

        var empty = api.Last("editMessageText");
        Assert.Contains(emptyMessage, Text(empty));
        Assert.Contains("Последняя успешная проверка", Text(empty));
        Assert.Equal(back, ButtonData(empty, backLabel));
        await Callback(ButtonData(empty, backLabel));
        if (command == "codes")
        {
            Assert.Equal("codes", ButtonData(api.Last("editMessageText"), "Все коды"));
        }
        else
        {
            Assert.Equal($"pair:{command}:{Pair.Id}", ButtonData(api.Last("editMessageText"), "Zenless Zone Zero × Game8"));
            Assert.Equal($"pair:{command}:{PetitPlanet.Id}", ButtonData(api.Last("editMessageText"), "Petit Planet × Game8"));
        }

        async Task OpenCatalogAsync()
        {
            await Command($"/{command}");
            await Callback(ButtonData(api.Last("sendMessage"), "Zenless Zone Zero × Game8"));
        }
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
        await Callback(ButtonData(api.Last("sendMessage"), "Zenless Zone Zero × Game8"));
        var card = api.Last("editMessageText");
        var text = Text(card);
        Assert.Contains("Подборка от 07.12.2026 12:00 Europe/Moscow утратила актуальность", text);
        Assert.DoesNotContain("ALPHA", text);
        Assert.DoesNotContain("STREAM", text);
        Assert.Equal("new", ButtonData(card, "Назад"));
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

    [Fact]
    public async Task ZzzWelcomeRendersARewardWithAnImageAsLocalizedPlainText()
    {
        var html = await System.IO.File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "Game8", "zzz-codes.html"), TestContext.Current.CancellationToken);
        var rewardCode = new Game8PageParser().Parse(html, Pair).Codes[0];
        Apply(rewardCode);
        await Callback($"confirm:{Pair.Id}:text");
        using var delivery = CreateDeliveryWorker();
        await delivery.RunOneAsync(TestContext.Current.CancellationToken);

        var welcome = api.Last("sendMessage");
        var text = WebUtility.HtmlDecode(Text(welcome));
        Assert.Contains("<code>3BRINGER1202</code>", text);
        Assert.Contains("🌈 Полихромы ×120", text);
        Assert.DoesNotContain("<a href=", text);
        Assert.DoesNotContain(rewardCode.Rewards[0].ImageUrl!.AbsoluteUri, text);
        Assert.True(welcome.Payload.GetProperty("link_preview_options").GetProperty("is_disabled").GetBoolean());
        Assert.Equal(1, api.Count("sendMessage"));
        Assert.Equal(0, api.Count("sendPhoto"));
        Assert.Empty(store.GetDueImmediateDeliveries(10));
    }

    [Fact]
    public void GenshinRewardsUseTheSameLabelsInAnotherSourceAndSavedCards()
    {
        var pair = PromoCodePair.GenshinImpactGame8 with
        {
            Id = "genshin-second", SourceId = "second", SourceName = "Second", SourceUrl = new Uri("https://example.org/")
        };
        (string Name, string Label)[] rewards =
        [
            ("Primogem", "🌟 Камень Истока"),
            ("Mora", "🪙 Мора"),
            ("Fine Enhancement Ore", "⛏️ Превосходная руда усиления"),
            ("Mystic Enhancement Ore", "💎 Волшебная руда усиления"),
            ("Adventurer's Experience", "📘 Опыт искателя приключений"),
            ("Hero's Wit", "📕 Опыт героя"),
            ("Geode of Replication", "🔮 Жеода воссоздания"),
            ("Bonus", "🎁 Bonus")
        ];
        var code = Code("ALPHA") with
        {
            Rewards = rewards.Select(item => new PromoCodeReward(item.Name, 1000, null)).ToArray()
        };
        var card = Assert.Single(TelegramCards.Render("Codes", pair, SubscriptionFormat.Text, [code]));
        var saved = string.Join("\n", rewards.Select(item =>
            $"{TelegramCards.Escape("🎁")} <a href=\"{pair.SourceUrl}\">{TelegramCards.Escape(item.Name + " ×1,000")}</a>"));
        foreach (var html in new[] { card, TelegramCards.PrepareSavedHtml(pair, saved) })
        {
            Assert.DoesNotContain("<a ", html);
            var text = WebUtility.HtmlDecode(html);
            Assert.All(rewards, item => Assert.Contains($"{item.Label} ×1,000", text));
        }
    }

    [Fact]
    public void SavedGenshinCodeLinksToRussianRedemptionPage()
    {
        const string saved = "<a href=\"https://genshin.hoyoverse.com/en/gift?code=ALPHA\">ALPHA</a>";
        Assert.Equal("<a href=\"https://genshin.hoyoverse.com/ru/gift?code=ALPHA\">ALPHA</a>",
            TelegramCards.PrepareSavedHtml(PromoCodePair.GenshinImpactGame8, saved));
    }

    [Theory]
    [InlineData("Stellar Jade", "💎 Звёздный нефрит")]
    [InlineData("Stellar Jades", "💎 Звёздный нефрит")]
    [InlineData("Fuel", "⛽ Топливо")]
    [InlineData("Refined Aether", "🧪 Очищенный эфир")]
    [InlineData("Traveler's Guide", "📖 Путеводитель путешественника")]
    [InlineData("Credit", "🪙 Кредиты")]
    [InlineData("Credits", "🪙 Кредиты")]
    [InlineData("Bottled Soda", "🎁 Bottled Soda")]
    public void StarRailRewardsAreLocalizedAcrossSourcesAndKeepOnlyTheRedemptionLink(string name, string label)
    {
        var pair = PromoCodePair.HonkaiStarRailGame8;
        var link = $"<a href=\"{pair.GetRedemptionUrl("ALPHA")}\">ALPHA</a>";
        var saved = $"{link}\n{TelegramCards.Escape("🎁")} <a href=\"https://game8.co/item\">{TelegramCards.Escape(name + " ×50")}</a>";
        Assert.Equal($"{link}\n{label} ×50", WebUtility.HtmlDecode(TelegramCards.PrepareSavedHtml(pair, saved)));

        var other = pair with { Id = "hsr-second", SourceId = "second", SourceName = "Second", SourceUrl = new Uri("https://example.org/") };
        var code = Code("ALPHA") with { Rewards = [new PromoCodeReward(name, 50, null)] };
        var card = Assert.Single(TelegramCards.Render("Codes", other, SubscriptionFormat.Link, [code]));
        Assert.Contains($"{link}\n{label} ×50", WebUtility.HtmlDecode(card));
    }

    [Fact]
    public void RewardsArePlainTextInBothFormatsForAnyGameAndSource()
    {
        var otherSource = PetitPlanet with
        {
            Id = "planet-second", SourceId = "second", SourceName = "Second", SourceUrl = new Uri("https://example.org/")
        };
        foreach (var pair in new[] { Pair, PetitPlanet, PromoCodePair.GenshinImpactGame8, PromoCodePair.HonkaiStarRailGame8,
            otherSource, otherSource with { GameName = "Other game" } })
        {
            var code = Code("ALPHA") with
            {
                Rewards = [new PromoCodeReward("Quartz", 3, null), new PromoCodeReward("Bonus", 2, null)]
            };
            var draft = TelegramCards.Plan(pair, DeliveryKind.NewCodes, [new(new DeliveryCode(code.Key, 1), code)]);
            var fragment = Assert.Single(Assert.Single(draft.Parts));
            var textCard = Assert.Single(TelegramCards.Render("Codes", pair, SubscriptionFormat.Text, [code]));
            var linkCard = Assert.Single(TelegramCards.Render("Codes", pair, SubscriptionFormat.Link, [code]));

            foreach (var html in new[] { textCard, fragment.Text, linkCard, fragment.Link })
            {
                var markup = XElement.Parse($"<root>{html}</root>");
                var quartz = pair.GameName == PetitPlanet.GameName ? "💎 Кварц" : "🎁 Quartz";
                Assert.Contains($"{quartz} ×3\n🎁 Bonus ×2", markup.Value);
                if (html == textCard || html == fragment.Text)
                {
                    Assert.Empty(markup.Elements("a"));
                    Assert.Equal("ALPHA", Assert.Single(markup.Elements("code")).Value);
                }
                else
                {
                    var anchor = Assert.Single(markup.Elements("a"));
                    Assert.Equal(pair.GetRedemptionUrl(code.Code).AbsoluteUri, anchor.Attribute("href")?.Value);
                    Assert.Equal(code.Code, anchor.Value);
                }
            }

            var legacy = $"<a href=\"{TelegramCards.Escape(pair.GetRedemptionUrl(code.Code).AbsoluteUri)}\">ALPHA</a>\n" +
                $"{TelegramCards.Escape("🎁 ")}<a href=\"{TelegramCards.Escape(pair.SourceUrl.AbsoluteUri)}\">{TelegramCards.Escape("Bonus ×2")}</a>";
            var restored = XElement.Parse($"<root>{TelegramCards.PrepareSavedHtml(pair, legacy)}</root>");
            Assert.Contains("🎁 Bonus ×2", restored.Value);
            Assert.Equal(pair.GetRedemptionUrl(code.Code).AbsoluteUri, Assert.Single(restored.Elements("a")).Attribute("href")?.Value);
        }
    }

    [Fact]
    public async Task SavedZzzDeliveryLocalizesRewardsAndKeepsOnlyTheRedemptionLink()
    {
        Apply(Code("ALPHA"));
        store.Subscribe(Owner, Pair.Id, SubscriptionFormat.Link);
        var job = Assert.Single(store.GetDueImmediateDeliveries(10));
        var redemptionUrl = Pair.GetRedemptionUrl("ALPHA").AbsoluteUri;
        var html = $"<a href=\"{WebUtility.HtmlEncode(redemptionUrl)}\">ALPHA</a>\n" +
            $"{WebUtility.HtmlEncode("📘 ")}<a href=\"https://game8.co/item\">{WebUtility.HtmlEncode("Senior Investigator Log ×1,200")}</a>\n" +
            WebUtility.HtmlEncode("🎁 Energy Transfer Fluid ×2");
        store.PlanDelivery([job], (_, items) => new DeliveryDraft("Welcome",
            [[new DeliveryFragment(items[0].Identity, html, html)]]));

        using var worker = CreateDeliveryWorker(ReopenStore());
        await worker.RunOneAsync(TestContext.Current.CancellationToken);

        var message = XElement.Parse($"<root>{Text(api.Last("sendMessage"))}</root>");
        Assert.Equal(redemptionUrl, Assert.Single(message.Elements("a")).Attribute("href")?.Value);
        Assert.Contains("📕 Журнал эксперта ×1,200\n💧 Жидкий проводник ×2", message.Value);
    }

    [Theory]
    [InlineData("https://game8.co/item")]
    [InlineData("https://elsewhere.example/reward")]
    [InlineData("https://game8.co.example/reward")]
    [InlineData("https://game8.co:8443/reward")]
    [InlineData("https://name@game8.co/reward")]
    public async Task PetitPlanetCatalogAndPersistedDeliveriesKeepRewardsAsPlainText(string href)
    {
        var reward = new PromoCodeReward("Energy & Power", 2, null);
        var code = Code("ALPHA") with { Rewards = [reward] };
        Assert.True(store.ApplySnapshot(PetitPlanet.Id, FirstDay, 1, new PromoCodeSnapshot([code], null)));
        var card = Assert.Single(TelegramCards.Render("Codes", PetitPlanet, SubscriptionFormat.Link, [code]));
        Assert.DoesNotContain(href, card);
        Assert.Contains("Energy &amp; Power", card);

        store.Subscribe(Owner, PetitPlanet.Id, SubscriptionFormat.Link);
        var job = Assert.Single(store.GetDueImmediateDeliveries(10));
        var legacyHtml = $"<a href=\"{PetitPlanet.GetRedemptionUrl(code.Code)}\">ALPHA</a> <a href=\"{href}\">Energy &amp; Power ×2</a>";
        store.PlanDelivery([job], (_, items) => new DeliveryDraft("Welcome",
            [[new DeliveryFragment(items[0].Identity, legacyHtml, legacyHtml)]]));
        using var worker = CreateDeliveryWorker(ReopenStore());
        await worker.RunOneAsync(TestContext.Current.CancellationToken);

        var message = XElement.Parse($"<root>{Text(api.Last("sendMessage"))}</root>");
        Assert.Contains("Energy & Power ×2", message.Value);
        Assert.Equal(PetitPlanet.GetRedemptionUrl(code.Code).AbsoluteUri, Assert.Single(message.Elements("a")).Attribute("href")?.Value);
    }

    [Theory]
    [InlineData("codes")]
    [InlineData("new")]
    public async Task CatalogPagesKeepNavigationAndCanBeRetriedAfterAFailedEdit(string action)
    {
        var backLabel = action == "codes" ? "В главное меню" : "Назад";
        var back = action == "codes" ? "menu" : action;
        Apply(Code("ALPHA") with { Note = new string('a', 2800) },
            Code("BETA") with { Note = new string('b', 2800) },
            Code("GAMMA") with { Note = new string('c', 2800) });
        api.RejectRepeatedEdits = true;

        await Callback($"pair:{action}:{Pair.Id}");
        var first = api.Last("editMessageText");
        var next = ButtonData(first, "2/3 →");
        Assert.Contains("ALPHA", Text(first));
        Assert.Equal(back, ButtonData(first, backLabel));

        await Callback($"pair:{action}:{Pair.Id}");
        api.RejectNextEdit = true;
        var error = await Assert.ThrowsAsync<ApiRequestException>(() => Callback(next));
        Assert.Equal(429, error.ErrorCode);
        await Callback(next);
        var middle = api.Last("editMessageText");
        Assert.Contains("BETA", Text(middle));
        Assert.Equal(back, ButtonData(middle, backLabel));

        await Callback(ButtonData(middle, "3/3 →"));
        var last = api.Last("editMessageText");
        Assert.Contains("GAMMA", Text(last));
        Assert.Equal(back, ButtonData(last, backLabel));
        await Callback(ButtonData(last, "← 2/3"));
        Assert.Equal(Text(middle), Text(api.Last("editMessageText")));
        Assert.Equal(0, api.Count("sendMessage"));
    }

    [Fact]
    public async Task HourlyDeliveryCombinesDueBatchesForOneSubscription()
    {
        store.SetNotificationHour(Owner, 14);
        store.Subscribe(Owner, Pair.Id, SubscriptionFormat.Link);
        Apply(Code("ALPHA"));
        clock.Now = clock.Now.AddDays(1);
        Assert.True(store.ApplySnapshot(Pair.Id, FirstDay.AddDays(1), 1,
            new PromoCodeSnapshot([Code("ALPHA"), Code("BETA")], null)));
        using var delivery = CreateDeliveryWorker();
        var token = TestContext.Current.CancellationToken;
        await delivery.RunOneAsync(token);
        Assert.Equal(0, api.Count("sendMessage"));

        clock.Now = clock.Now.AddHours(2);
        var group = Assert.Single(store.GetDueHourlyDeliveries(clock.Now));
        Assert.Equal(2, group.Deliveries.Count);
        await delivery.PlanHourlyGroupAsync(group, token);
        Assert.Empty(store.GetDueHourlyDeliveries(clock.Now));
        await delivery.RunOneAsync(token);

        var html = Text(api.Last("sendMessage"));
        Assert.Contains("code=ALPHA", html);
        Assert.Contains("code=BETA", html);
        Assert.Equal(1, api.Count("sendMessage"));
        Assert.Null(store.GetNextDeliveryPlan());
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, 2, 2)]
    [InlineData(HttpStatusCode.TooManyRequests, null, 30)]
    [InlineData(HttpStatusCode.Unauthorized, null, 60)]
    public async Task TelegramWidePauseSurvivesRestart(HttpStatusCode status, int? retryAfter, int expectedDelay)
    {
        store.Subscribe(Owner, Pair.Id, SubscriptionFormat.Text);
        store.Subscribe(Other, Pair.Id, SubscriptionFormat.Text);
        Apply(Code("ALPHA"));
        var error = JsonSerializer.Serialize(new
        {
            ok = false,
            error_code = (int)status,
            description = status.ToString(),
            parameters = retryAfter is { } seconds ? new { retry_after = seconds } : null
        }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
        api.OverrideSend = _ => FakeApi.Reply(status, error);
        using var delivery = CreateDeliveryWorker();
        var token = TestContext.Current.CancellationToken;

        await delivery.RunOneAsync(token);
        var due = clock.Now.AddSeconds(expectedDelay);
        Assert.Equal(due, store.GetNextDeliveryPlan()?.DueAt);
        Assert.Equal(1, api.Count("sendMessage"));
        Assert.Equal(due, await delivery.RunOneAsync(token));
        Assert.Equal(1, api.Count("sendMessage"));

        var resumedStore = ReopenStore();
        using var resumedDelivery = CreateDeliveryWorker(resumedStore);
        clock.Now = due.AddTicks(-1);
        Assert.Equal(due, await resumedDelivery.RunOneAsync(token));
        Assert.Equal(1, api.Count("sendMessage"));

        api.OverrideSend = null;
        clock.Now = due;
        await resumedDelivery.RunOneAsync(token);
        Assert.Equal(2, api.Count("sendMessage"));
        clock.Now = due.AddMilliseconds(50);
        await resumedDelivery.RunOneAsync(token);
        Assert.Equal(Other, api.Last("sendMessage").Payload.GetProperty("chat_id").GetInt64());
        Assert.Null(resumedStore.GetNextDeliveryPlan());
        Assert.Empty(resumedStore.GetDueImmediateDeliveries(10));
    }

    [Fact]
    public async Task PermanentBadRequestCancelsOnlyTheRejectedDelivery()
    {
        store.Subscribe(Owner, Pair.Id, SubscriptionFormat.Text);
        store.Subscribe(Other, Pair.Id, SubscriptionFormat.Text);
        Apply(Code("ALPHA"));
        api.OverrideSend = call => ChatId(call) == Owner
            ? FakeApi.Reply(HttpStatusCode.BadRequest, """
                {"ok":false,"error_code":400,"description":"Bad Request: cannot send this message"}
                """)
            : null;
        using var delivery = CreateDeliveryWorker();
        var token = TestContext.Current.CancellationToken;

        await delivery.RunOneAsync(token);
        var remaining = Assert.IsType<DeliverySlot>(store.GetNextDeliveryPlan());
        Assert.Equal(Other, store.GetDeliveryPart(remaining.Id)?.Subscription.ChatId);
        Assert.Single(store.GetSubscriptions(Owner));

        clock.Now = clock.Now.AddMilliseconds(50);
        await delivery.RunOneAsync(token);

        Assert.Equal([Owner, Other], api.Calls.Where(call => call.Method == "sendMessage").Select(ChatId));
        Assert.Null(store.GetNextDeliveryPlan());
        Assert.Empty(store.GetDueImmediateDeliveries(10));
    }

    [Fact]
    public async Task RepeatedTemporaryFailuresCapBackoffAtFiveMinutes()
    {
        store.Subscribe(Owner, Pair.Id, SubscriptionFormat.Text);
        Apply(Code("ALPHA"));
        api.OverrideSend = _ => throw new HttpRequestException("Temporary mock network error");
        using var delivery = CreateDeliveryWorker();
        var token = TestContext.Current.CancellationToken;
        int[] delays = [5, 10, 20, 40, 80, 160, 300, 300];

        for (var attempt = 0; attempt < delays.Length; attempt++)
        {
            await delivery.RunOneAsync(token);
            var due = clock.Now.AddSeconds(delays[attempt]);
            Assert.Equal(due, store.GetNextDeliveryPlan()?.DueAt);
            clock.Now = due.AddTicks(-1);
            Assert.Equal(due, await delivery.RunOneAsync(token));
            Assert.Equal(attempt + 1, api.Count("sendMessage"));
            clock.Now = due;
        }

        api.OverrideSend = null;
        await delivery.RunOneAsync(token);

        Assert.Equal(delays.Length + 1, api.Count("sendMessage"));
        Assert.Null(store.GetNextDeliveryPlan());
    }

    [Fact]
    public async Task RestartResumesAtTheFailedPartUsingCurrentFormatAndValidCodes()
    {
        var subscription = store.Subscribe(Owner, Pair.Id, SubscriptionFormat.Text).Subscription;
        var a = Code("ALPHA") with { Note = new string('a', 2800) };
        var b = Code("BETA") with { Note = new string('b', 2800) };
        var c = Code("GAMMA") with { Note = new string('c', 2800) };
        Apply(a, b, c);
        using var delivery = CreateDeliveryWorker();
        var token = TestContext.Current.CancellationToken;

        await delivery.RunOneAsync(token);
        Assert.Contains("<code>ALPHA</code>", Text(api.Last("sendMessage")));
        Assert.Equal(clock.Now.AddSeconds(1), await delivery.RunOneAsync(token));
        api.OverrideSend = _ => throw new HttpRequestException("Temporary mock network error");
        clock.Now = clock.Now.AddSeconds(1);
        await delivery.RunOneAsync(token);
        Assert.Contains("<code>BETA</code>", Text(api.Last("sendMessage")));
        Assert.Equal(clock.Now.AddSeconds(5), store.GetNextDeliveryPlan()?.DueAt);

        var reopened = ReopenStore();
        Assert.True(reopened.ChangeFormat(Owner, Pair.Id, subscription.Id, SubscriptionFormat.Link));
        Assert.True(reopened.ApplySnapshot(Pair.Id, FirstDay.AddDays(1), 1, new PromoCodeSnapshot([a, b], null)));
        using var resumedDelivery = CreateDeliveryWorker(reopened);
        api.OverrideSend = null;
        clock.Now = clock.Now.AddSeconds(5);
        await resumedDelivery.RunOneAsync(token);
        Assert.Contains("code=BETA", Text(api.Last("sendMessage")));
        Assert.DoesNotContain("code=ALPHA", Text(api.Last("sendMessage")));
        clock.Now = clock.Now.AddSeconds(1);
        await resumedDelivery.RunOneAsync(token);

        Assert.Equal(3, api.Count("sendMessage"));
        Assert.All(api.Calls.Where(call => call.Method == "sendMessage"),
            call => Assert.InRange(XElement.Parse($"<root>{Text(call)}</root>").Value.Length, 1, 4096));
        Assert.DoesNotContain(api.Calls.Where(call => call.Method == "sendMessage"),
            call => Text(call).Contains("GAMMA", StringComparison.Ordinal));
        Assert.Null(reopened.GetNextDeliveryPlan());
        Assert.Empty(reopened.GetDueImmediateDeliveries(10));
    }

    [Fact]
    public async Task DatedPetitPlanetCardsSplitAndSavedDeliveryResumesWithFilteredLinks()
    {
        var first = Code("ALPHA") with { SourceDateAdded = "12-08", Note = new string('a', 2800) };
        var second = Code("BETA") with
        {
            SourceDateAdded = "02-29",
            Note = new string('b', 2800),
            Rewards = [new PromoCodeReward("Quartz", 3, null)]
        };
        var subscription = store.Subscribe(Owner, PetitPlanet.Id, SubscriptionFormat.Text).Subscription;
        Assert.True(store.ApplySnapshot(PetitPlanet.Id, FirstDay, 1, new PromoCodeSnapshot([first, second], null)));
        var cards = TelegramCards.Render("Petit Planet", PetitPlanet, SubscriptionFormat.Text, [first, second]);
        Assert.Equal(2, cards.Count);
        Assert.Contains(DatedLine("8 декабря"), cards[0]);
        Assert.Contains(DatedLine("29 февраля"), cards[1]);
        Assert.All(cards, card => Assert.InRange(XElement.Parse($"<root>{card}</root>").Value.Length, 1, 4096));

        var job = Assert.Single(store.GetDueImmediateDeliveries(10));
        store.PlanDelivery([job], (kind, items) =>
        {
            var draft = TelegramCards.Plan(PetitPlanet, kind, items);
            Assert.Equal(2, draft.Parts.Length);
            var fragment = Assert.Single(draft.Parts[1]);
            draft.Parts[1][0] = fragment with
            {
                Link = fragment.Link +
                    $"\n{WebUtility.HtmlEncode("🎁 ")}<a href=\"https://game8.co/coin\">{WebUtility.HtmlEncode("Dough ×5")}</a>" +
                    $"\n{WebUtility.HtmlEncode("🎁 ")}<a href=\"https://elsewhere.example/reward\">{WebUtility.HtmlEncode("Curio Sea Whistle ×2")}</a>"
            };
            return draft;
        });
        var token = TestContext.Current.CancellationToken;
        using var delivery = CreateDeliveryWorker();
        await delivery.RunOneAsync(token);
        Assert.Contains("<code>ALPHA</code>", Text(api.Last("sendMessage")));

        var reopened = ReopenStore();
        Assert.True(reopened.ChangeFormat(Owner, PetitPlanet.Id, subscription.Id, SubscriptionFormat.Link));
        using var resumedDelivery = CreateDeliveryWorker(reopened);
        clock.Now = clock.Now.AddSeconds(1);
        await resumedDelivery.RunOneAsync(token);

        var message = Text(api.Last("sendMessage"));
        Assert.Contains(DatedLine("29 февраля"), message);
        Assert.DoesNotContain("ALPHA", message);
        var markup = XElement.Parse($"<root>{message}</root>");
        Assert.Contains("💎 Кварц ×3", markup.Value);
        Assert.Contains("🪙 Монетка ×5\n🎺 Чудесный морской рожок ×2", markup.Value);
        var anchor = Assert.Single(markup.Elements("a"));
        Assert.Equal("https://planet.hoyoverse.com/ru-ru/redeem?code=BETA", anchor.Attribute("href")?.Value);
        Assert.Equal("BETA", anchor.Value);
        Assert.InRange(markup.Value.Length, 1, 4096);
        Assert.Null(reopened.GetNextDeliveryPlan());
        Assert.Equal(2, api.Count("sendMessage"));
    }

    [Fact]
    public async Task ExpiringBetweenPlanningAndDeliveryCompletesWithoutSending()
    {
        store.Subscribe(Owner, Pair.Id, SubscriptionFormat.Text);
        var expiresAt = clock.Now.AddSeconds(5);
        Apply(Code("STREAM") with { Sections = PromoCodeSection.Livestream, ExpiresAt = expiresAt });
        var job = Assert.Single(store.GetDueImmediateDeliveries(10));
        store.PlanDelivery([job], (kind, items) => TelegramCards.Plan(Pair, kind, items));

        using var delivery = CreateDeliveryWorker();
        clock.Now = expiresAt;
        await delivery.RunOneAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, api.Count("sendMessage"));
        Assert.Null(store.GetNextDeliveryPlan());
        Assert.Empty(store.GetDueImmediateDeliveries(10));
    }

    [Fact]
    public async Task BlockedChatStopsReceivingBatchesAndAnotherChatCanStillReceive()
    {
        store.Subscribe(Owner, Pair.Id, SubscriptionFormat.Text);
        store.Subscribe(Other, Pair.Id, SubscriptionFormat.Text);
        Apply(Code("ALPHA"));
        api.OverrideSend = call => call.Payload.GetProperty("chat_id").GetInt64() == Owner
            ? FakeApi.Reply(HttpStatusCode.Forbidden, """
                {"ok":false,"error_code":403,"description":"Forbidden: bot was blocked by the user"}
                """)
            : null;
        using var delivery = CreateDeliveryWorker();
        var token = TestContext.Current.CancellationToken;
        await delivery.RunOneAsync(token);
        Assert.Equal(1, api.Count("sendMessage"));
        Assert.Equal(clock.Now.AddMilliseconds(50), await delivery.RunOneAsync(token));
        clock.Now = clock.Now.AddMilliseconds(50);
        await delivery.RunOneAsync(token);
        Assert.Equal(Other, api.Last("sendMessage").Payload.GetProperty("chat_id").GetInt64());

        clock.Now = clock.Now.AddDays(1);
        var reopened = ReopenStore();
        Assert.True(reopened.ApplySnapshot(Pair.Id, FirstDay.AddDays(1), 1, new PromoCodeSnapshot([Code("BETA")], null)));
        Assert.Equal(Other, Assert.Single(reopened.GetDueImmediateDeliveries(10)).Subscription.ChatId);

        api.OverrideSend = null;
        await Command("/start");
        clock.Now = clock.Now.AddDays(1);
        Assert.True(reopened.ApplySnapshot(Pair.Id, FirstDay.AddDays(2), 1, new PromoCodeSnapshot([Code("GAMMA")], null)));
        Assert.Contains(reopened.GetDueImmediateDeliveries(10), job => job.Subscription.ChatId == Owner);
    }

    [Fact]
    public async Task SenderSkipsAStoredPlanAfterUnsubscription()
    {
        Apply(Code("ALPHA"));
        var subscription = store.Subscribe(Owner, Pair.Id, SubscriptionFormat.Text).Subscription;
        var job = Assert.Single(store.GetDueImmediateDeliveries(10));
        store.PlanDelivery([job], (kind, items) => TelegramCards.Plan(Pair, kind, items));
        Assert.True(store.Unsubscribe(Owner, Pair.Id, subscription.Id));

        using var delivery = CreateDeliveryWorker();
        await delivery.RunOneAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, api.Count("sendMessage"));
        Assert.Null(store.GetNextDeliveryPlan());
    }

    [Fact]
    public async Task HostedWorkerWakesForAWelcomeWhileWaitingForAFutureDelivery()
    {
        var backgroundClock = new TimerClock(clock.Now);
        var storage = new PromoCodeStore(new SqliteDatabase(path, DatabaseKey), backgroundClock, Moscow);
        Assert.True(storage.ApplySnapshot(Pair.Id, FirstDay, 1, new PromoCodeSnapshot([Code("ALPHA")], null)));
        storage.Subscribe(Other, Pair.Id, SubscriptionFormat.Text);
        var job = Assert.Single(storage.GetDueImmediateDeliveries(10));
        storage.PlanDelivery([job], (kind, items) => TelegramCards.Plan(Pair, kind, items));
        var pending = Assert.IsType<DeliverySlot>(storage.GetNextDeliveryPlan());
        var part = Assert.IsType<DeliveryPart>(storage.GetDeliveryPart(pending.Id));
        var retryDelay = TimeSpan.FromMinutes(10);
        storage.RetryDeliveryPart(part, backgroundClock.Now + retryDelay, backgroundClock.Now);

        using var delivery = new TelegramDeliveryWorker(storage, new HourlyNotificationQueue(storage, backgroundClock, Moscow),
            new TelegramMessages(bot), Pairs, backgroundClock, NullLogger<TelegramDeliveryWorker>.Instance);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await delivery.StartAsync(timeout.Token);
        try
        {
            var hourlyWait = await backgroundClock.Timers.Reader.ReadAsync(timeout.Token);
            var senderWait = await backgroundClock.Timers.Reader.ReadAsync(timeout.Token);
            Assert.Equal(TimeSpan.FromHours(1), hourlyWait.DueAfter);
            Assert.Equal(retryDelay, senderWait.DueAfter);
            Assert.Equal(0, api.Count("sendMessage"));

            storage.Subscribe(Owner, Pair.Id, SubscriptionFormat.Link);
            var resumedWait = await backgroundClock.Timers.Reader.ReadAsync(timeout.Token);

            var welcome = Assert.Single(api.Calls, call => call.Method == "sendMessage");
            Assert.Equal(Owner, ChatId(welcome));
            Assert.Contains("code=ALPHA", Text(welcome));
            Assert.Equal(retryDelay, resumedWait.DueAfter);
            Assert.Equal(pending.Id, storage.GetNextDeliveryPlan()?.Id);
            Assert.Empty(storage.GetDueImmediateDeliveries(10));
        }
        finally
        {
            await delivery.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public void CardsSplitLongHtmlWithCompleteTagsAndEmojis()
    {
        var code = Code("ALPHA") with
        {
            Note = string.Concat(Enumerable.Repeat("<&🌟", 1500)),
            Rewards = [new PromoCodeReward("Polychrome", 120, new Uri("https://img.game8.co/icon.png"))]
        };

        var cards = TelegramCards.Render("Коды", Pair, SubscriptionFormat.Text, [code]);

        Assert.True(cards.Count > 1);
        Assert.All(cards, card =>
        {
            var parsed = XElement.Parse($"<root>{card}</root>");
            Assert.InRange(parsed.Value.Length, 1, 4096);
            Assert.InRange(Encoding.UTF8.GetByteCount(card), 1, TelegramCards.HtmlByteLimit);
            Assert.DoesNotContain("�", parsed.Value);
        });
        var text = string.Concat(cards.Select(card => XElement.Parse($"<root>{card}</root>").Value));
        Assert.Contains("🌈 Полихромы ×120", text);
        Assert.EndsWith(code.Note, text);
    }

    [Fact]
    public void CardsAndDeliveryPartsKeepTheSameRewardsWithinTheHtmlByteLimit()
    {
        var pair = PetitPlanet with
        {
            RedemptionUrlTemplate = $"https://example.test/redeem?token={new string('a', 1800)}&code={{code}}"
        };
        var codes = Enumerable.Range(1, 20).Select(index => Code($"CODE{index}") with
        {
            Rewards = [new PromoCodeReward($"Награда {index}", 1, null)]
        }).ToArray();
        var cards = TelegramCards.Render("Коды", pair, SubscriptionFormat.Link, codes);
        var draft = TelegramCards.Plan(pair, DeliveryKind.NewCodes,
            codes.Select(code => new DeliveryItem(new DeliveryCode(code.Key, 1), code)).ToArray());
        var linkedParts = draft.Parts.Select(part => draft.Heading + "\n\n" + string.Join("\n\n", part.Select(item => item.Link))).ToArray();
        var textParts = draft.Parts.Select(part => draft.Heading + "\n\n" + string.Join("\n\n", part.Select(item => item.Text))).ToArray();
        var expectedLinks = codes.Select(code => pair.GetRedemptionUrl(code.Code).AbsoluteUri);

        Assert.True(cards.Count > 1);
        Assert.True(draft.Parts.Length > 1);
        Assert.Equal(expectedLinks, Links(cards));
        Assert.Equal(expectedLinks, Links(linkedParts));
        Assert.Empty(Links(textParts));
        foreach (var parts in new[] { cards, linkedParts, textParts })
        {
            var displayedText = string.Join("\n", parts.Select(part => XElement.Parse($"<root>{part}</root>").Value));
            Assert.All(codes, code => Assert.Contains(Assert.Single(code.Rewards).DisplayText + "\n", displayedText + "\n"));
        }
        Assert.All(cards.Concat(linkedParts).Concat(textParts),
            html => Assert.InRange(Encoding.UTF8.GetByteCount(html), 1, TelegramCards.HtmlByteLimit));

        var oversized = pair with { RedemptionUrlTemplate = $"https://example.test/redeem?token={new string('a', 3000)}&code={{code}}" };
        var fallback = Assert.Single(TelegramCards.Render("Коды", oversized, SubscriptionFormat.Link, [codes[0]]));
        Assert.Contains($"<code>{codes[0].Code}</code>", fallback);
        Assert.DoesNotContain("<a ", fallback);

        var oversizedSaved = "<b>Коды</b>\n" + string.Join("\n", codes.Select(code =>
            $"<a href=\"{TelegramCards.Escape(pair.GetRedemptionUrl(code.Code).AbsoluteUri)}\">{code.Code}</a>"));
        var restored = TelegramCards.PrepareSavedHtml(pair, oversizedSaved);
        Assert.InRange(Encoding.UTF8.GetByteCount(restored), 1, TelegramCards.HtmlByteLimit);
        Assert.Equal("Коды\n" + string.Join("\n", codes.Select(code => code.Code)), restored);

        static IEnumerable<string?> Links(IEnumerable<string> parts) => parts
            .SelectMany(part => XElement.Parse($"<root>{part}</root>").Elements("a"))
            .Select(anchor => anchor.Attribute("href")?.Value);
    }

    [Fact]
    public void SavedLongRewardLinksAreRemovedWithoutRemovingOtherFormatting()
    {
        var pair = PetitPlanet with { GameName = "Other game" };
        var codeLink = $"<a href=\"{pair.GetRedemptionUrl("ALPHA")}\">ALPHA</a>";
        var rewards = Enumerable.Range(1, 20).Select(index =>
            $"<a href=\"https://game8.co/items/{index}?description={new string('a', 1800)}\">Reward ×1</a>");
        var legacyHtml = $"<b>Codes</b>\n{codeLink}\n" + string.Join("\n", rewards);
        Assert.True(Encoding.UTF8.GetByteCount(legacyHtml) > TelegramCards.HtmlByteLimit);

        var restored = TelegramCards.PrepareSavedHtml(pair, legacyHtml);

        Assert.Equal($"<b>Codes</b>\n{codeLink}\n" + string.Join("\n", Enumerable.Repeat("Reward ×1", 20)), restored);
    }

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

    private Task Command(string text) => updates.HandleAsync(
        new Update { Message = new Message { Id = 1, Chat = new Chat { Id = Owner, Type = ChatType.Private }, Text = text } },
        "PromoTestBot", TestContext.Current.CancellationToken);

    private PromoCodeStore ReopenStore()
    {
        var database = new SqliteDatabase(path, DatabaseKey);
        database.Initialize(Moscow, Pairs);
        return new PromoCodeStore(database, clock, Moscow);
    }

    private TelegramDeliveryWorker CreateDeliveryWorker(PromoCodeStore? storage = null)
    {
        var targetStore = storage ?? store;
        return new TelegramDeliveryWorker(targetStore, new HourlyNotificationQueue(targetStore, clock, Moscow),
            new TelegramMessages(bot), Pairs, clock, NullLogger<TelegramDeliveryWorker>.Instance);
    }

    private async Task DrainDeliveriesAsync(TelegramDeliveryWorker delivery, CancellationToken token)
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

    private Task Callback(string data, long chat = Owner, long? sender = null, InlineKeyboardMarkup? markup = null,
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

    private void Apply(params PromoCode[] codes) =>
        Assert.True(store.ApplySnapshot(Pair.Id, FirstDay, 1, new PromoCodeSnapshot(codes, null)));

    private static PromoCode Code(string value) =>
        new(value, value, null, [new PromoCodeReward("Polychrome", 120, null)], PromoCodeSection.Active, null, null, false);

    private static PromoCode Expired() =>
        Code("EXPIRED") with { Sections = PromoCodeSection.Livestream, DeclaredExpired = true, Note = "Game8 says <expired>." };

    private static string Text(ApiCall call) => call.Payload.GetProperty("text").GetString()!;

    private static long ChatId(ApiCall call) =>
        long.Parse(call.Payload.GetProperty("chat_id").ToString(), System.Globalization.CultureInfo.InvariantCulture);

    private static string DatedLine(string dayAndMonth) => $"\nДобавлен на Game8 {dayAndMonth}\n";

    private static string?[] Buttons(ApiCall call) =>
        call.Payload.GetProperty("reply_markup").GetProperty("inline_keyboard").EnumerateArray()
            .SelectMany(row => row.EnumerateArray()).Select(button => button.GetProperty("callback_data").GetString()).ToArray();

    private static string ButtonData(ApiCall call, string label) =>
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

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FixtureHttpHandler(IReadOnlyDictionary<Uri, string> pages, List<Uri> requested) : HttpMessageHandler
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

    private sealed record ApiCall(string Method, JsonElement Payload);

    private sealed class TestLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    private sealed class FakeApi : HttpMessageHandler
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

    [Fact]
    public async Task BadRequestPreservesRemainingParts()
    {
        store.Subscribe(Owner, Pair.Id, SubscriptionFormat.Text);
        Apply(new[] { "ALPHA", "BETA", "GAMMA" }.Select(name => Code(name) with { Note = new string('a', 2800) }).ToArray());
        using var worker = CreateDeliveryWorker();
        for (var index = 0; index < 3; index++)
        {
            api.AuthorizationFailure = index == 1 ? ("sendMessage", HttpStatusCode.BadRequest) : null;
            await worker.RunOneAsync(TestContext.Current.CancellationToken);
            clock.Now = clock.Now.AddSeconds(1);
        }

        Assert.Equal(3, api.Count("sendMessage"));
        Assert.Contains("GAMMA", Text(api.Last("sendMessage")));
        Assert.Null(store.GetNextDeliveryPlan());
    }

    [Fact]
    public async Task FailedAcknowledgementAllowsHourButNotDeletion()
    {
        api.AuthorizationFailure = ("answerCallbackQuery", HttpStatusCode.BadRequest);
        await Callback("hour:18");
        Assert.Equal(18, store.GetNotificationHour(Owner));
        const string confirm = "confirm-delete-data";
        var markup = new InlineKeyboardMarkup([[InlineKeyboardButton.WithCallbackData("Удалить", confirm)]]);
        await Assert.ThrowsAsync<ApiRequestException>(() => Callback(confirm, markup: markup));
        Assert.Equal(18, store.GetNotificationHour(Owner));
    }

    [Fact]
    public async Task ChangingHourMovesAnUnstartedPlan()
    {
        store.Subscribe(Owner, Pair.Id, SubscriptionFormat.Text);
        Apply(Code("ALPHA"));
        store.PlanDelivery(store.GetDueImmediateDeliveries(1), (kind, items) => TelegramCards.Plan(Pair, kind, items));
        var plan = Assert.IsType<DeliverySlot>(store.GetNextDeliveryPlan());
        await Callback("hour:18");
        Assert.Equal(clock.Now.AddHours(6), store.GetNextDeliveryPlan()?.DueAt);
        Assert.Null(store.GetDeliveryPart(plan.Id));
        await Callback("hour:now");
        Assert.NotNull(store.GetDeliveryPart(plan.Id));
    }

    [Fact]
    public async Task MissingMenuIsSentAgain()
    {
        api.MissingMenu = true;
        await Callback("menu");
        Assert.Equal(1, api.Count("sendMessage"));
        Assert.Contains("subscribe", Buttons(api.Last("sendMessage")));
    }
}
