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
    public async Task GenshinCatalogIncludesActivationLink()
    {
        var pair = PromoGame.GenshinImpact;
        new SqliteDatabase(path, DatabaseKey).Initialize(Moscow, pair);
        var handler = new TelegramUpdateHandler(bot, new TelegramMessages(bot), store, [Pair, pair], Moscow);
        Assert.True(store.ApplySnapshot(pair.Id, FirstDay, 1, new PromoCodeSnapshot([Code("GENSHINGIFT")], null)));
        store.Subscribe(Owner, pair.Id);

        await Callback("codes", handler: handler);
        await Callback(ButtonData(api.Last("editMessageText"), "Genshin Impact"), handler: handler);

        var html = Text(api.Last("editMessageText"));
        Assert.Contains("<a href=\"https://genshin.hoyoverse.com/ru/gift?code=GENSHINGIFT\">Активировать</a>", html);
    }

    [Fact]
    public async Task TwoSitesHaveOneGameOneSubscriptionAndOneWelcome()
    {
        Apply(Code("SAME") with { Sources = ["game8", "prydwen"] });
        await Callback($"confirm:{Pair.Id}");
        await Callback($"confirm:{Pair.Id}");
        Assert.Single(store.GetSubscriptions(Owner));
        using var delivery = CreateDeliveryWorker();
        await DrainDeliveriesAsync(delivery, TestContext.Current.CancellationToken);
        var html = Text(Assert.Single(api.Calls, call => call.Method == "sendMessage"));
        Assert.Contains("Game8, Prydwen", html);
        Assert.Contains("<code>SAME</code>", html);
        Assert.Contains("code=SAME", html);
    }

    [Fact]
    public async Task BothGamesHaveIndependentTelegramSubscriptionsAndDelivery()
    {
        var token = TestContext.Current.CancellationToken;
        var planetCode = Code("PLANET") with { SourceDateAdded = "12-08" };
        Apply(Code("ZZZCODE"));
        Assert.True(store.ApplySnapshot(PetitPlanet.Id, FirstDay, 1, new PromoCodeSnapshot([planetCode], null)));

        foreach (var pair in new[] { Pair, PetitPlanet })
        {
            await Command("/subscribe");
            Assert.Contains($"game:subscribe:{Pair.Id}", Buttons(api.Last("sendMessage")));
            Assert.Contains($"game:subscribe:{PetitPlanet.Id}", Buttons(api.Last("sendMessage")));
            await Callback(ButtonData(api.Last("sendMessage"), $"{pair.GameName}"));
            await Callback(ButtonData(api.Last("editMessageText"), "Подтвердить"));
        }

        await Callback($"confirm:{Pair.Id}", chat: Other);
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

        foreach (var command in new[] { "codes", "new" })
        {
            await Command($"/{command}");
            await Callback(ButtonData(api.Last("sendMessage"), "Petit Planet"));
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
        await Callback(ButtonData(api.Last("sendMessage"), "Petit Planet"));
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
    public async Task RegisteredServicesDeliverAcrossGamesAndKeepThePetitPlanetBatchAfterRestart()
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
            pages.Add(pair.Game8Url, await System.IO.File.ReadAllTextAsync(Path.Combine(fixtures, fixture), token));
        }

        var prydwen = Pair.Pages.Single(page => page.SourceId == "prydwen").SourceUrl;
        pages[prydwen] = CardSourceTests.Prydwen(prydwen.AbsoluteUri, "3BRINGER1202");
        var planetHtml = pages[PetitPlanet.Game8Url];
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
                Assert.Equal(["game8", "prydwen"], Assert.Single(catalog.GetCatalog(Pair.Id).ActiveCodes,
                    code => code.Key == "3BRINGER1202").Sources);
                Assert.Equal(5, catalog.GetCatalog(genshin.Id).ActiveCodes.Count);
                Assert.Equal(7, catalog.GetCatalog(starRail.Id).ActiveCodes.Count);
                await UseButtonAsync(handler, Owner, $"confirm:{Pair.Id}");
                await UseButtonAsync(handler, Owner, $"confirm:{PetitPlanet.Id}");
                await UseButtonAsync(handler, Other, $"confirm:{Pair.Id}");
                foreach (var (chat, pair) in new[] { (Owner, genshin), (Other, starRail) })
                {
                    await UseButtonAsync(handler, chat, $"game:codes:{pair.Id}");
                    var html = Text(api.Last("editMessageText"));
                    foreach (var active in catalog.GetCatalog(pair.Id).ActiveCodes)
                    {
                        Assert.Contains($"<a href=\"{pair.GetRedemptionUrl(active.Code)}\">Активировать</a>", html);
                    }
                    await UseButtonAsync(handler, chat, "subscribe");
                    await UseButtonAsync(handler, chat, ButtonData(api.Last("editMessageText"), $"{pair.GameName}"));
                    await UseButtonAsync(handler, chat, ButtonData(api.Last("editMessageText"), "Подтвердить"));
                }

                await DrainDeliveriesAsync(delivery, token);
                Assert.Equal(5, api.Count("sendMessage"));
                var genshinWelcome = MessageFor(genshin);
                Assert.Equal(Owner, ChatId(genshinWelcome));
                Assert.Contains("<a href=\"https://genshin.hoyoverse.com/ru/gift?code=BDDXLL2RKD9S\">Активировать</a>", Text(genshinWelcome));
                Assert.DoesNotContain("game8.co", Text(genshinWelcome));
                Assert.Contains("🌟 Камень Истока ×60", WebUtility.HtmlDecode(Text(genshinWelcome)));
                Assert.DoesNotContain("THEWORLDSHELOVES", Text(genshinWelcome));
                var starRailWelcome = MessageFor(starRail);
                Assert.Equal(Other, ChatId(starRailWelcome));
                Assert.Contains("<a href=\"https://hsr.hoyoverse.com/gift?code=AeonAha\">Активировать</a>", Text(starRailWelcome));
                Assert.DoesNotContain("game8.co", Text(starRailWelcome));
                Assert.Contains("💎 Звёздный нефрит ×50", WebUtility.HtmlDecode(Text(starRailWelcome)));
                var planetWelcome = Assert.Single(api.Calls, call => call.Method == "sendMessage" && Text(call).Contains("Petit Planet"));
                var welcomeText = WebUtility.HtmlDecode(Text(planetWelcome));
                var secondSource = PetitPlanet with { Id = "petit-planet-source2" };
                var secondSourceCards = TelegramCards.Render("Second source", secondSource, planetCodes);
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
                pages[PetitPlanet.Game8Url] = planetHtml.Insert(planetHtml.IndexOf("</table>", StringComparison.Ordinal), newRow);
                pages[genshin.Game8Url] = pages[genshin.Game8Url].Replace("BDDXLL2RKD9S", "GENSHINNEW2026", StringComparison.Ordinal);
                pages[starRail.Game8Url] = pages[starRail.Game8Url].Replace("AeonAha", "StarRailNew2026", StringComparison.Ordinal);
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
                Assert.StartsWith("<b>Промокоды для Petit Planet</b>", WebUtility.HtmlDecode(Text(notice)));
                Assert.Contains("💎 Кварц ×3", WebUtility.HtmlDecode(Text(notice)));
                Assert.Contains($"https://planet.hoyoverse.com/ru-ru/redeem?code={newCode}", Text(notice));
                Assert.Contains(DatedLine("9 декабря"), Text(notice));
                Assert.DoesNotContain("PTPL1204LIFE3", Text(notice));
                var batch = Assert.IsType<BatchView>(catalog.GetLatestBatch(PetitPlanet.Id));
                batchId = batch.Id;
                Assert.Equal(newCode, Assert.Single(batch.ActiveCodes).Key);
                lastSuccess = Assert.IsType<DateTimeOffset>(catalog.GetCatalog(PetitPlanet.Id).LastSuccessfulAt);

                clock.Now = clock.Now.AddDays(1);
                pages[PetitPlanet.Game8Url] = "<html><title>Incomplete response</title></html>";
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
            await UseButtonAsync(reopenedHandler, Owner, ButtonData(api.Last("editMessageText"), "Petit Planet"));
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
