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
public sealed class TelegramIntegrationTests : TelegramTestContext
{
    [Fact]
    public async Task GenshinAllCodesLinksActiveCodesEvenWithTextSubscription()
    {
        var pair = PromoGame.GenshinImpact;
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
        var games = new[] { Pair, PetitPlanet, other };
        var messages = new TelegramMessages(bot);
        var handler = new TelegramUpdateHandler(bot, messages, store, games, Moscow);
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
            messages, games, clock, NullLogger<TelegramDeliveryWorker>.Instance);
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
        Assert.Equal(Pair.Id, Assert.Single(store.GetSubscriptions(Owner)).GameId);
        Assert.Equal(18, store.GetNotificationHour(Owner));

        Assert.True(store.ApplySnapshot(Pair.Id, FirstDay.AddDays(1), 1, new PromoCodeSnapshot([Code("ZZZNEW")], null)));
        var groups = store.GetDueHourlyDeliveries(clock.Now.AddDays(1));
        var ownerGroup = Assert.Single(groups);
        Assert.Equal(Owner, ownerGroup.Subscription.ChatId);
        Assert.Equal(Pair.Id, ownerGroup.Subscription.GameId);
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
        var genshin = PromoGame.GenshinImpact;
        var starRail = PromoGame.HonkaiStarRail;
        var pairFixtures = new (PromoGame Pair, string Fixture)[]
        {
            (Pair, "zzz-codes.html"),
            (PetitPlanet, "petit-planet-codes.html"),
            (genshin, "genshin-impact-codes.html"),
            (starRail, "honkai-star-rail-codes.html")
        };
        var expectedRequests = pairFixtures.SelectMany(item => item.Pair.Pages.Select(page => page.SourceUrl)).ToArray();
        var pages = new Dictionary<Uri, string>();
        foreach (var (pair, fixture) in pairFixtures)
        {
            pages.Add(pair.Pages[1].SourceUrl, "<html>Incomplete</html>");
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
                Assert.Equal(expectedRequests.OrderBy(u => u.AbsoluteUri), requested.OrderBy(u => u.AbsoluteUri));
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
            Assert.Equal(Enumerable.Repeat(expectedRequests, 3).SelectMany(urls => urls).OrderBy(u => u.AbsoluteUri), requested.OrderBy(u => u.AbsoluteUri));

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

        ApiCall MessageFor(PromoGame pair, int skip = 0) => Assert.Single(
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
}
