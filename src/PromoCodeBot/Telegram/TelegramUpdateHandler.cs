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
    TimeZoneInfo timeZone,
    ILogger<TelegramUpdateHandler>? logger = null)
{
    private const string ConfirmDataDeletion = "confirm-delete-data";
    private readonly Dictionary<string, PromoCodePair> pairs = configuredPairs.ToDictionary(pair => pair.Id, StringComparer.Ordinal);

    /// <summary>Обрабатывает команды, текст и нажатия кнопок, проверяя входные данные и владельца подписки.</summary>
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

            var fields = callback.Data.Split(':');
            var action = fields[0] switch
            {
                "start" or "menu" or "subscribe" or "subscribe-list" or "subscriptions" or "unsubscribe" or
                "codes" or "new" or "notifications" or "hour" or "game" or "pair" or "card" or "signup" or "signup-list" or
                "confirm" or "format" or "set" or "delete" or "delete-list" or "confirm-delete" or
                "delete-data" or ConfirmDataDeletion => fields[0],
                _ => "unknown"
            };
            if (fields is [ConfirmDataDeletion] &&
                origin.ReplyMarkup?.InlineKeyboard.Any(row => row.Any(button => button.CallbackData == ConfirmDataDeletion)) != true)
            {
                await bot.AnswerCallbackQuery(callback.Id, "Эта кнопка больше недоступна.", cancellationToken: cancellationToken);
                return;
            }

            logger?.LogInformation("Telegram menu action {Action}.", action);
            await bot.AnswerCallbackQuery(callback.Id, cancellationToken: cancellationToken);
            await HandleActionAsync(new ChatTarget(origin.Chat.Id, origin.MessageId, cancellationToken), fields);
        }
        else if (update.Message is { Chat.Type: ChatType.Private, Text: { } text } message &&
            ReadCommand(text, botUsername) is { } command)
        {
            logger?.LogInformation("Telegram command /{Command}.", command);
            await HandleActionAsync(new ChatTarget(message.Chat.Id, null, cancellationToken), [command]);
        }
    }

    // Маршрутизация callback-команд одновременно проверяет структуру данных и наличие указанной игры/подписки.
    private Task HandleActionAsync(ChatTarget target, string[] fields) => fields switch
    {
        ["start"] => StartAsync(target),
        ["menu"] => ShowStartAsync(target),
        ["subscribe" or "subscribe-list"] => ShowGamesAsync(target, fields[0]),
        ["subscriptions"] => ShowSubscriptionsAsync(target, removeOnly: false),
        ["unsubscribe"] => ShowSubscriptionsAsync(target, removeOnly: true),
        ["codes" or "new"] => OpenCodesAsync(target, fields[0]),
        ["notifications"] or ["notifications", "subscriptions"] => ShowNotificationHoursAsync(target, ParentMenu(fields)),
        ["hour", var hour, ..] when (fields.Length == 2 || fields is [_, _, "subscriptions"]) &&
            (hour == "now" || (TryReadId(hour, out var value) && value <= 23)) =>
            SetNotificationHourAsync(target, hour == "now" ? null : int.Parse(hour, CultureInfo.InvariantCulture), ParentMenu(fields)),
        ["game", "subscribe" or "subscribe-list" or "codes" or "new", var id] when pairs.TryGetValue(id, out var pair) =>
            ShowSourcesAsync(target, fields[1], pair),
        ["pair", "subscribe" or "subscribe-list", var id] when pairs.TryGetValue(id, out var pair) =>
            ShowSignupFormatAsync(target, pair, fields[1]),
        ["pair", "codes" or "new", var id] when pairs.TryGetValue(id, out var pair) =>
            ShowCodesAsync(target, fields[1], pair, $"game:{fields[1]}:{pair.Id}"),
        ["card", "codes" or "new", var id, var page, ..]
            when (fields.Length == 4 || fields is [_, _, _, _, "menu"]) && pairs.TryGetValue(id, out var pair) &&
                int.TryParse(page, NumberStyles.None, CultureInfo.InvariantCulture, out var index) =>
            ShowCodesAsync(target, fields[1], pair, fields.Length == 5 ? "menu" : $"game:{fields[1]}:{pair.Id}", index),
        ["signup" or "signup-list", var id, "text" or "link"] when pairs.TryGetValue(id, out var pair) =>
            ShowConfirmationAsync(target, pair, ParseFormat(fields[2]), fields[0] == "signup-list" ? "subscribe-list" : "subscribe"),
        ["confirm", var id, "text" or "link"] when pairs.TryGetValue(id, out var pair) =>
            ConfirmAsync(target, pair, ParseFormat(fields[2])),
        ["format", var id, var subscriptionId] when pairs.TryGetValue(id, out var pair) && TryReadId(subscriptionId, out var enrollment) =>
            ShowFormatChangeAsync(target, pair, enrollment),
        ["set", var id, var subscriptionId, "text" or "link"] when pairs.TryGetValue(id, out var pair) && TryReadId(subscriptionId, out var enrollment) =>
            ChangeFormatAsync(target, pair, enrollment, ParseFormat(fields[3])),
        ["delete" or "delete-list", var id, var subscriptionId] when pairs.TryGetValue(id, out var pair) && TryReadId(subscriptionId, out var enrollment) =>
            ShowUnsubscribeConfirmationAsync(target, pair, enrollment, fields[0] == "delete-list" ? "unsubscribe" : "subscriptions"),
        ["confirm-delete", var id, var subscriptionId] when pairs.TryGetValue(id, out var pair) && TryReadId(subscriptionId, out var enrollment) =>
            UnsubscribeAsync(target, pair, enrollment),
        ["delete-data"] => ShowDataDeletionConfirmationAsync(target),
        [ConfirmDataDeletion] => DeleteChatDataAsync(target),
        _ => ShowStaleButtonAsync(target)
    };

    private Task StartAsync(ChatTarget target)
    {
        store.UnblockDeliveries(target.Id);
        return ShowStartAsync(target);
    }

    private Task ShowStartAsync(ChatTarget target) =>
        messages.MenuAsync(target, "Я показываю промокоды и присылаю новые коды по подписке.",
            Keyboard(
                [Button("Подписаться", "subscribe")],
                [Button("Все коды", "codes"), Button("Новые", "new")],
                [Button("Мои подписки", "subscriptions"), Button("Время уведомлений", "notifications")]));

    private Task ShowGamesAsync(ChatTarget target, string action) =>
        messages.MenuAsync(target, "Выберите игру.",
            WithBack(action == "subscribe-list" ? "subscriptions" : "menu", pairs.Values.DistinctBy(pair => pair.GameName)
                .Select(pair => new[] { Button(pair.GameName, $"game:{action}:{pair.Id}") }).ToArray()));

    private Task ShowSourcesAsync(ChatTarget target, string action, PromoCodePair selected) =>
        messages.MenuAsync(target, "Выберите источник.",
            WithBack(action, pairs.Values.Where(pair => pair.GameName == selected.GameName)
                .Select(pair => new[] { Button(pair.SourceName, $"pair:{action}:{pair.Id}") }).ToArray()));

    private Task ShowSignupFormatAsync(ChatTarget target, PromoCodePair pair, string action) =>
        messages.MenuAsync(target, $"<b>{PairName(pair)}</b>\nВыберите формат промокодов.",
            FormatKeyboard($"{(action == "subscribe-list" ? "signup-list" : "signup")}:{pair.Id}", $"game:{action}:{pair.Id}"));

    private Task ShowConfirmationAsync(ChatTarget target, PromoCodePair pair, SubscriptionFormat format, string action) =>
        messages.MenuAsync(target, $"Подписаться на <b>{PairName(pair)}</b>?\n({FormatLabel(format)}).",
            WithBack($"pair:{action}:{pair.Id}",
                [Button("Подтвердить", $"confirm:{pair.Id}:{FormatId(format)}"),
                 Button("Отмена", action == "subscribe-list" ? "subscriptions" : "menu")]));

    private async Task ConfirmAsync(ChatTarget target, PromoCodePair pair, SubscriptionFormat format)
    {
        var result = store.Subscribe(target.Id, pair.Id, format);
        if (!result.Created)
        {
            await messages.MenuAsync(target, $"Подписка на <b>{PairName(pair)}</b> уже оформлена.",
                WithBack("menu", [Button("Мои подписки", "subscriptions")]));
            return;
        }

        var status = result.CatalogStatus switch
        {
            SubscriptionCatalogStatus.WaitingForFirstCheck => "\nЖду первой проверки источника.",
            SubscriptionCatalogStatus.NoActiveCodes => "\nДействующих кодов пока нет.",
            _ => ""
        };
        await messages.MenuAsync(target, $"Подписка на <b>{PairName(pair)}</b> оформлена.{status}",
            WithBack("menu", [Button("Мои подписки", "subscriptions"), Button("Время уведомлений", "notifications")]));
    }

    private Task ShowSubscriptionsAsync(ChatTarget target, bool removeOnly)
    {
        var subscriptions = store.GetSubscriptions(target.Id).Where(subscription => pairs.ContainsKey(subscription.PairId)).ToArray();
        var rows = new List<InlineKeyboardButton[]>();
        if (subscriptions.Length == 0)
        {
            rows.Add([Button("Подписаться", removeOnly ? "subscribe" : "subscribe-list")]);
        }
        foreach (var subscription in subscriptions)
        {
            var pair = pairs[subscription.PairId];
            var id = FormattableString.Invariant($"{pair.Id}:{subscription.Id}");
            rows.Add(removeOnly
                ? [Button($"{pair.GameName} × {pair.SourceName}", $"delete-list:{id}")]
                : [Button($"{pair.GameName} × {pair.SourceName}", $"format:{id}"), Button("Отписаться", $"delete:{id}")]);
        }

        if (removeOnly)
        {
            rows.Add([Button("Удалить данные из базы бота", "delete-data")]);
        }
        else if (subscriptions.Length > 0)
        {
            rows.Add([Button("Время уведомлений", "notifications:subscriptions"), Button("Добавить подписку", "subscribe-list")]);
        }

        var header = subscriptions.Length == 0 ? "Активных подписок пока нет." :
            removeOnly ? "Выберите подписку для отмены." : "<b>Мои подписки</b>";
        var lines = subscriptions.Select(subscription => $"{PairName(pairs[subscription.PairId])} ({FormatLabel(subscription.Format)})");
        return messages.MenuAsync(target, string.Join("\n", lines.Prepend(header)), WithBack("menu", rows.ToArray()));
    }

    private Task ShowDataDeletionConfirmationAsync(ChatTarget target) =>
        messages.MenuAsync(target,
            "Удалить данные этого чата из базы бота? Подписки и настройки будут удалены, а рассылка остановится. Записи в логах сохранятся.",
            Keyboard([Button("Удалить данные", ConfirmDataDeletion), Button("Отмена", "unsubscribe")]));

    private Task DeleteChatDataAsync(ChatTarget target)
    {
        store.DeleteChatData(target.Id);
        return messages.MenuAsync(target, "Ваши данные удалены из базы бота.", WithBack("menu"));
    }

    private Task ShowFormatChangeAsync(ChatTarget target, PromoCodePair pair, long enrollment) =>
        OwnsSubscription(target, pair, enrollment)
            ? messages.MenuAsync(target, $"Выберите формат для <b>{PairName(pair)}</b>.",
                FormatKeyboard(FormattableString.Invariant($"set:{pair.Id}:{enrollment}"), "subscriptions"))
            : ShowStaleButtonAsync(target);

    private Task ChangeFormatAsync(ChatTarget target, PromoCodePair pair, long enrollment, SubscriptionFormat format) =>
        store.ChangeFormat(target.Id, pair.Id, enrollment, format)
            ? ShowSubscriptionsAsync(target, removeOnly: false)
            : ShowStaleButtonAsync(target);

    private Task ShowUnsubscribeConfirmationAsync(ChatTarget target, PromoCodePair pair, long enrollment, string back) =>
        OwnsSubscription(target, pair, enrollment)
            ? messages.MenuAsync(target, $"Отменить подписку на <b>{PairName(pair)}</b>?",
                WithBack(back, [Button("Отписаться", FormattableString.Invariant($"confirm-delete:{pair.Id}:{enrollment}"))]))
            : ShowStaleButtonAsync(target);

    // Идентификаторы из старых кнопок считаются недействительными, если подписка уже удалена или заменена.
    private bool OwnsSubscription(ChatTarget target, PromoCodePair pair, long enrollment) =>
        store.GetSubscriptions(target.Id).Any(subscription => subscription.PairId == pair.Id && subscription.Id == enrollment);

    private Task UnsubscribeAsync(ChatTarget target, PromoCodePair pair, long enrollment) =>
        store.Unsubscribe(target.Id, pair.Id, enrollment)
            ? messages.MenuAsync(target, $"Подписка на <b>{PairName(pair)}</b> отменена.",
                WithBack("subscriptions"))
            : ShowStaleButtonAsync(target);

    private Task ShowNotificationHoursAsync(ChatTarget target, string back)
    {
        var current = store.GetNotificationHour(target.Id);
        var suffix = back == "subscriptions" ? ":subscriptions" : "";
        var rows = Enumerable.Range(0, 24).Select(hour =>
            Button($"{(current == hour ? "✓ " : "")}{HourLabel(hour)}", FormattableString.Invariant($"hour:{hour}{suffix}")))
            .Chunk(4).ToList();
        rows.Add([Button(current is null ? "✓ Сразу" : "Сразу", $"hour:now{suffix}"), Button("Назад", back)]);
        return messages.MenuAsync(target,
            $"Выберите время отправки уведомлений ({TelegramCards.Escape(timeZone.Id)}).", new InlineKeyboardMarkup(rows));
    }

    private Task SetNotificationHourAsync(ChatTarget target, int? hour, string back)
    {
        store.SetNotificationHour(target.Id, hour);
        return ShowNotificationHoursAsync(target, back);
    }

    private Task OpenCodesAsync(ChatTarget target, string action)
    {
        var subscriptions = store.GetSubscriptions(target.Id);
        return pairs.Count == 1 && subscriptions is [var subscription] && pairs.TryGetValue(subscription.PairId, out var pair)
            ? ShowCodesAsync(target, action, pair, "menu") : ShowGamesAsync(target, action);
    }

    private Task ShowCodesAsync(ChatTarget target, string action, PromoCodePair pair, string back, int page = 0)
    {
        var format = store.GetSubscriptions(target.Id).FirstOrDefault(subscription => subscription.PairId == pair.Id)?.Format
            ?? SubscriptionFormat.Text;
        var name = $"{pair.GameName} × {pair.SourceName}";
        var backButton = action == "codes" ? Button("В главное меню", "menu") : Button("Назад", back);
        if (action == "codes")
        {
            var catalog = store.GetCatalog(pair.Id);
            if (catalog.LastSuccessfulAt is not { } checkedAt)
            {
                return ShowWaitingAsync(target, pair, backButton);
            }

            var heading = $"{name} — все коды\nПоследняя успешная проверка {LocalDate(checkedAt)}";
            return ShowCatalogPageAsync(target, pair, action, backButton, page, TelegramCards.Render(heading, pair, format,
                catalog.ActiveCodes, catalog.ExpiredLivestreamCodes, catalog.AlternativeCodesNote));
        }

        var (lastSuccessfulAt, batch) = store.GetNewCodes(pair.Id);
        if (lastSuccessfulAt is not { } checkedAtForBatch)
        {
            return ShowWaitingAsync(target, pair, backButton);
        }

        var checkDate = LocalDate(checkedAtForBatch);
        if (batch is null)
        {
            return messages.MenuAsync(target,
                $"<b>{PairName(pair)}</b>\nНовых подборок пока нет.\nПоследняя успешная проверка {TelegramCards.Escape(checkDate)}",
                Keyboard([backButton]));
        }

        var detected = LocalDate(batch.DetectedAt);
        return batch.ActiveCodes.Count == 0
            ? messages.MenuAsync(target, $"<b>{PairName(pair)}</b>\nПодборка от {TelegramCards.Escape(detected)} утратила актуальность.\n" +
                $"Последняя успешная проверка {TelegramCards.Escape(checkDate)}", Keyboard([backButton]))
            : ShowCatalogPageAsync(target, pair, action, backButton, page, TelegramCards.Render(
                $"{name} - состав базы от {detected}\nПоследняя успешная проверка {checkDate}", pair, format, batch.ActiveCodes));
    }

    private Task ShowCatalogPageAsync(
        ChatTarget target, PromoCodePair pair, string action, InlineKeyboardButton back, int requestedPage, IReadOnlyList<string> cards)
    {
        var page = Math.Min(requestedPage, cards.Count - 1);
        var navigation = new List<InlineKeyboardButton>(2);
        if (page > 0)
        {
            navigation.Add(PageButton($"← {page}/{cards.Count}", page - 1));
        }

        if (page + 1 < cards.Count)
        {
            navigation.Add(PageButton($"{page + 2}/{cards.Count} →", page + 1));
        }

        var keyboard = navigation.Count == 0 ? Keyboard([back]) : Keyboard(navigation.ToArray(), [back]);
        return messages.ShowCatalogCardAsync(target, pair.Id, action, cards[page], page, cards.Count, keyboard);

        InlineKeyboardButton PageButton(string label, int index) => Button(label,
            FormattableString.Invariant($"card:{action}:{pair.Id}:{index}{(action == "new" && back.CallbackData == "menu" ? ":menu" : "")}"));
    }

    private Task ShowWaitingAsync(ChatTarget target, PromoCodePair pair, InlineKeyboardButton back) =>
        messages.MenuAsync(target, $"<b>{PairName(pair)}</b>\nДанные ещё не получены. Жду первой проверки источника.", Keyboard([back]));

    private Task ShowStaleButtonAsync(ChatTarget target) =>
        messages.MenuAsync(target, "Эта кнопка больше недоступна.", WithBack("menu"));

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

    private static string ParentMenu(string[] fields) => fields[^1] == "subscriptions" ? "subscriptions" : "menu";

    private static InlineKeyboardMarkup FormatKeyboard(string prefix, string back) =>
        WithBack(back, [Button("Текст", $"{prefix}:text"), Button("Ссылка", $"{prefix}:link")]);

    private static InlineKeyboardMarkup WithBack(string back, params InlineKeyboardButton[][] rows) =>
        Keyboard([.. rows, [Button("Назад", back)]]);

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
