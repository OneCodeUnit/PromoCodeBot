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
public sealed class TelegramMenuTests : TelegramTestContext
{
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
    public async Task CatalogUsesTextWithoutSubscriptionAndHidesExpiredStreamCodes()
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
        Assert.DoesNotContain("Истекли", html);
        Assert.DoesNotContain("EXPIRED", html);
        Assert.DoesNotContain("Game8 says", html);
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
        Assert.True(store.ApplySnapshot(Pair.Id, FirstDay.AddDays(1), 1, new PromoCodeSnapshot([stream], null) { ArchivedKeys = ["ALPHA"] }));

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
    public async Task MissingMenuIsSentAgain()
    {
        api.MissingMenu = true;
        await Callback("menu");
        Assert.Equal(1, api.Count("sendMessage"));
        Assert.Contains("subscribe", Buttons(api.Last("sendMessage")));
    }
}
