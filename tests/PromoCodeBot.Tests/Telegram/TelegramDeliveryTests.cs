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
public sealed class TelegramDeliveryTests : TelegramTestContext
{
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
        Assert.True(reopened.ApplySnapshot(Pair.Id, FirstDay.AddDays(1), 1, new PromoCodeSnapshot([a, b], null) { ArchivedKeys = ["GAMMA"] }));
        Assert.True(reopened.ApplySnapshot(Pair.Id, FirstDay.AddDays(2), 3, new PromoCodeSnapshot([c], null)));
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
}
