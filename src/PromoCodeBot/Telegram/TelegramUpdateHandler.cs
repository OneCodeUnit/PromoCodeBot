using System.Globalization;
using System.Text;
using PromoCodeBot.Catalog;
using PromoCodeBot.Storage;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace PromoCodeBot.Telegram;

internal sealed class TelegramUpdateHandler(
    ITelegramBotClient bot,
    TelegramMessages messages,
    PromoCodeStore store,
    IEnumerable<PromoCodePair> configuredPairs,
    TimeZoneInfo timeZone)
{
    private readonly Dictionary<string, PromoCodePair> pairs = configuredPairs.ToDictionary(pair => pair.Id, StringComparer.Ordinal);

    public async Task HandleAsync(Update update, string? botUsername, CancellationToken cancellationToken)
    {
        if (update.CallbackQuery is { } callback)
        {
            if (callback.Message is not { Chat.Type: ChatType.Private } origin ||
                origin.Chat.Id != callback.From.Id || string.IsNullOrEmpty(callback.Data) || Encoding.UTF8.GetByteCount(callback.Data) > 64)
            {
                await bot.AnswerCallbackQuery(callback.Id, "Откройте меню в личном чате с ботом.",
                    cancellationToken: cancellationToken);
                return;
            }

            await bot.AnswerCallbackQuery(callback.Id, cancellationToken: cancellationToken);
            await HandleActionAsync(new ChatTarget(origin.Chat.Id, origin.MessageId, cancellationToken), callback.Data.Split(':'));
        }
        else if (update.Message is { Chat.Type: ChatType.Private, Text: { } text } message &&
            ReadCommand(text, botUsername) is { } command)
        {
            await HandleActionAsync(new ChatTarget(message.Chat.Id, null, cancellationToken), [command]);
        }
    }

    private Task HandleActionAsync(ChatTarget target, string[] fields) => fields switch
    {
        ["start"] => ShowStartAsync(target),
        ["subscribe"] => ShowGamesAsync(target, "subscribe"),
        ["subscriptions"] => ShowSubscriptionsAsync(target, removeOnly: false),
        ["unsubscribe"] => ShowSubscriptionsAsync(target, removeOnly: true),
        ["codes" or "new"] => OpenCodesAsync(target, fields[0]),
        ["notifications"] => ShowNotificationHoursAsync(target),
        ["hour", var hour] when hour == "now" || (TryReadId(hour, out var value) && value <= 23) =>
            SetNotificationHourAsync(target, hour == "now" ? null : int.Parse(hour, CultureInfo.InvariantCulture)),
        ["game", "subscribe" or "codes" or "new", var id] when pairs.TryGetValue(id, out var pair) =>
            ShowSourcesAsync(target, fields[1], pair),
        ["pair", "subscribe", var id] when pairs.TryGetValue(id, out var pair) => ShowSignupFormatAsync(target, pair),
        ["pair", "codes" or "new", var id] when pairs.TryGetValue(id, out var pair) => ShowCodesAsync(target, fields[1], pair),
        ["signup", var id, "text" or "link"] when pairs.TryGetValue(id, out var pair) =>
            ShowConfirmationAsync(target, pair, ParseFormat(fields[2])),
        ["confirm", var id, "text" or "link"] when pairs.TryGetValue(id, out var pair) =>
            ConfirmAsync(target, pair, ParseFormat(fields[2])),
        ["format", var id, var subscriptionId] when pairs.TryGetValue(id, out var pair) && TryReadId(subscriptionId, out var enrollment) =>
            ShowFormatChangeAsync(target, pair, enrollment),
        ["set", var id, var subscriptionId, "text" or "link"] when pairs.TryGetValue(id, out var pair) && TryReadId(subscriptionId, out var enrollment) =>
            ChangeFormatAsync(target, pair, enrollment, ParseFormat(fields[3])),
        ["delete", var id, var subscriptionId] when pairs.TryGetValue(id, out var pair) && TryReadId(subscriptionId, out var enrollment) =>
            UnsubscribeAsync(target, pair, enrollment),
        _ => ShowStaleButtonAsync(target)
    };

    private Task ShowStartAsync(ChatTarget target) => messages.MenuAsync(target,
        "Я показываю промокоды и присылаю новые коды по подписке.",
        Keyboard(
            [Button("Подписаться", "subscribe")],
            [Button("Все коды", "codes"), Button("Новые", "new")],
            [Button("Мои подписки", "subscriptions"), Button("Время уведомлений", "notifications")]));

    private Task ShowGamesAsync(ChatTarget target, string action) =>
        messages.MenuAsync(target, "Выберите игру.",
            Keyboard(pairs.Values.DistinctBy(pair => pair.GameName)
                .Select(pair => new[] { Button(pair.GameName, $"game:{action}:{pair.Id}") }).ToArray()));

    private Task ShowSourcesAsync(ChatTarget target, string action, PromoCodePair selected) =>
        messages.MenuAsync(target, "Выберите источник.",
            Keyboard(pairs.Values.Where(pair => pair.GameName == selected.GameName)
                .Select(pair => new[] { Button(pair.SourceName, $"pair:{action}:{pair.Id}") }).ToArray()));

    private Task ShowSignupFormatAsync(ChatTarget target, PromoCodePair pair) =>
        messages.MenuAsync(target, $"<b>{PairName(pair)}</b>\nВыберите формат промокодов.",
            FormatKeyboard($"signup:{pair.Id}"));

    private Task ShowConfirmationAsync(ChatTarget target, PromoCodePair pair, SubscriptionFormat format) =>
        messages.MenuAsync(target, $"Подписаться на <b>{PairName(pair)}</b>?\nФормат — {FormatLabel(format)}.",
            Keyboard([Button("Подтвердить", $"confirm:{pair.Id}:{FormatId(format)}"), Button("Отмена", "start")]));

    private async Task ConfirmAsync(ChatTarget target, PromoCodePair pair, SubscriptionFormat format)
    {
        var result = store.Subscribe(target.Id, pair.Id, format);
        if (!result.Created)
        {
            await messages.MenuAsync(target, $"Подписка на <b>{PairName(pair)}</b> уже оформлена.",
                Keyboard([Button("Мои подписки", "subscriptions")]));
            return;
        }

        var status = result.CatalogStatus switch
        {
            SubscriptionCatalogStatus.WaitingForFirstCheck => "\nЖду первой проверки источника.",
            SubscriptionCatalogStatus.NoActiveCodes => "\nДействующих кодов пока нет.",
            _ => ""
        };
        await messages.MenuAsync(target, $"Подписка на <b>{PairName(pair)}</b> оформлена.{status}",
            Keyboard([Button("Мои подписки", "subscriptions"), Button("Время уведомлений", "notifications")]));

        if (result.CatalogStatus == SubscriptionCatalogStatus.HasActiveCodes &&
            store.GetPendingWelcome(result.Subscription) is { } delivery)
        {
            if (delivery.Codes.Count > 0)
            {
                var cards = TelegramCards.Render($"{pair.GameName} × {pair.SourceName} — действующие коды",
                    pair, delivery.Format, delivery.Codes);
                await messages.SendCardsAsync(target, cards);
            }

            store.CompleteWelcome(delivery);
        }
    }

    private Task ShowSubscriptionsAsync(ChatTarget target, bool removeOnly)
    {
        var subscriptions = store.GetSubscriptions(target.Id).Where(subscription => pairs.ContainsKey(subscription.PairId)).ToArray();
        if (subscriptions.Length == 0)
        {
            return messages.MenuAsync(target, "Активных подписок пока нет.", Keyboard([Button("Подписаться", "subscribe")]));
        }

        var header = removeOnly ? "Выберите подписку для отмены." : "<b>Мои подписки</b>";
        var lines = subscriptions.Select(subscription => $"{PairName(pairs[subscription.PairId])} — {FormatLabel(subscription.Format)}");
        var rows = new List<InlineKeyboardButton[]>();
        foreach (var subscription in subscriptions)
        {
            var pair = pairs[subscription.PairId];
            var id = FormattableString.Invariant($"{pair.Id}:{subscription.Id}");
            rows.Add(removeOnly
                ? [Button($"{pair.GameName} × {pair.SourceName}", $"delete:{id}")]
                : [Button($"Формат · {pair.GameName} × {pair.SourceName}", $"format:{id}"), Button("Отписаться", $"delete:{id}")]);
        }

        if (!removeOnly)
        {
            rows.Add([Button("Время уведомлений", "notifications"), Button("Добавить подписку", "subscribe")]);
        }

        return messages.MenuAsync(target, $"{header}\n{string.Join("\n", lines)}", new InlineKeyboardMarkup(rows));
    }

    private Task ShowFormatChangeAsync(ChatTarget target, PromoCodePair pair, long enrollment) =>
        store.GetSubscriptions(target.Id).Any(subscription => subscription.PairId == pair.Id && subscription.Id == enrollment)
            ? messages.MenuAsync(target, $"Выберите формат для <b>{PairName(pair)}</b>.",
                FormatKeyboard(FormattableString.Invariant($"set:{pair.Id}:{enrollment}")))
            : ShowStaleButtonAsync(target);

    private Task ChangeFormatAsync(ChatTarget target, PromoCodePair pair, long enrollment, SubscriptionFormat format) =>
        store.ChangeFormat(target.Id, pair.Id, enrollment, format)
            ? ShowSubscriptionsAsync(target, removeOnly: false)
            : ShowStaleButtonAsync(target);

    private Task UnsubscribeAsync(ChatTarget target, PromoCodePair pair, long enrollment) =>
        store.Unsubscribe(target.Id, pair.Id, enrollment)
            ? messages.MenuAsync(target, $"Подписка на <b>{PairName(pair)}</b> отменена.",
                Keyboard([Button("Мои подписки", "subscriptions")]))
            : ShowStaleButtonAsync(target);

    private Task ShowNotificationHoursAsync(ChatTarget target)
    {
        var current = store.GetNotificationHour(target.Id);
        var rows = Enumerable.Range(0, 24).Select(hour =>
            Button($"{(current == hour ? "✓ " : "")}{HourLabel(hour)}", FormattableString.Invariant($"hour:{hour}")))
            .Chunk(4).ToList();
        rows.Add([Button(current is null ? "✓ Сразу" : "Сразу", "hour:now"), Button("Назад", "start")]);
        return messages.MenuAsync(target,
            $"Выберите час для всех подписок ({TelegramCards.Escape(timeZone.Id)}).", new InlineKeyboardMarkup(rows));
    }

    private Task SetNotificationHourAsync(ChatTarget target, int? hour)
    {
        store.SetNotificationHour(target.Id, hour);
        return ShowNotificationHoursAsync(target);
    }

    private Task OpenCodesAsync(ChatTarget target, string action)
    {
        var subscriptions = store.GetSubscriptions(target.Id);
        return pairs.Count == 1 && subscriptions is [var subscription] && pairs.TryGetValue(subscription.PairId, out var pair)
            ? ShowCodesAsync(target, action, pair) : ShowGamesAsync(target, action);
    }

    private Task ShowCodesAsync(ChatTarget target, string action, PromoCodePair pair)
    {
        var format = store.GetSubscriptions(target.Id).FirstOrDefault(subscription => subscription.PairId == pair.Id)?.Format
            ?? SubscriptionFormat.Text;
        var name = $"{pair.GameName} × {pair.SourceName}";
        if (action == "codes")
        {
            var catalog = store.GetCatalog(pair.Id);
            if (catalog.LastSuccessfulAt is not { } checkedAt)
            {
                return ShowWaitingAsync(target, pair);
            }

            var heading = $"{name} — все коды\nПоследняя успешная проверка {LocalDate(checkedAt)}";
            return messages.ShowCatalogCardsAsync(target, TelegramCards.Render(heading, pair, format,
                catalog.ActiveCodes, catalog.ExpiredLivestreamCodes, catalog.AlternativeCodesNote));
        }

        var (lastSuccessfulAt, batch) = store.GetNewCodes(pair.Id);
        if (lastSuccessfulAt is not { } checkedAtForBatch)
        {
            return ShowWaitingAsync(target, pair);
        }

        var checkDate = LocalDate(checkedAtForBatch);
        if (batch is null)
        {
            return messages.MenuAsync(target,
                $"<b>{PairName(pair)}</b>\nНовых подборок пока нет.\nПоследняя успешная проверка {TelegramCards.Escape(checkDate)}");
        }

        var detected = LocalDate(batch.DetectedAt);
        return batch.ActiveCodes.Count == 0
            ? messages.MenuAsync(target, $"<b>{PairName(pair)}</b>\nПодборка от {TelegramCards.Escape(detected)} утратила актуальность.\n" +
                $"Последняя успешная проверка {TelegramCards.Escape(checkDate)}")
            : messages.ShowCatalogCardsAsync(target, TelegramCards.Render(
                $"{name} — подборка от {detected}\nПоследняя успешная проверка {checkDate}", pair, format, batch.ActiveCodes));
    }

    private Task ShowWaitingAsync(ChatTarget target, PromoCodePair pair) =>
        messages.MenuAsync(target, $"<b>{PairName(pair)}</b>\nДанные ещё не получены. Жду первой проверки источника.");

    private Task ShowStaleButtonAsync(ChatTarget target) =>
        messages.MenuAsync(target, "Эта кнопка больше недоступна.", Keyboard([Button("Открыть меню", "start")]));

    private static string? ReadCommand(string text, string? botUsername)
    {
        var command = text.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (command is null || !command.StartsWith('/'))
        {
            return null;
        }

        var parts = command[1..].Split('@', 2);
        if (parts.Length == 2 && !parts[1].Equals(botUsername, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return parts[0] is "start" or "subscribe" or "subscriptions" or "unsubscribe" or "codes" or "new" or "notifications"
            ? parts[0] : null;
    }

    private string LocalDate(DateTimeOffset utc) =>
        $"{TimeZoneInfo.ConvertTime(utc, timeZone).ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture)} " +
        timeZone.Id;

    private static string HourLabel(int hour) => FormattableString.Invariant($"{hour:00}:00");
    private static string PairName(PromoCodePair pair) => TelegramCards.Escape($"{pair.GameName} × {pair.SourceName}");
    private static bool TryReadId(string input, out long value) =>
        long.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    private static string FormatLabel(SubscriptionFormat format) => format == SubscriptionFormat.Text ? "текст" : "ссылка";
    private static string FormatId(SubscriptionFormat format) => format == SubscriptionFormat.Text ? "text" : "link";
    private static SubscriptionFormat ParseFormat(string format) => format == "text" ? SubscriptionFormat.Text : SubscriptionFormat.Link;

    private static InlineKeyboardMarkup FormatKeyboard(string prefix) =>
        Keyboard([Button("Текст", $"{prefix}:text"), Button("Ссылка", $"{prefix}:link")]);

    private static InlineKeyboardMarkup Keyboard(params InlineKeyboardButton[][] rows) => new(rows);

    private static InlineKeyboardButton Button(string text, string callbackData)
    {
        if (Encoding.UTF8.GetByteCount(callbackData) > 64)
        {
            throw new InvalidDataException("Telegram callback data must fit in 64 bytes.");
        }

        return InlineKeyboardButton.WithCallbackData(text, callbackData);
    }
}
