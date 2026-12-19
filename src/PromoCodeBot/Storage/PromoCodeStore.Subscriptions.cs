using System.Text.Json;
using Microsoft.Data.Sqlite;
using PromoCodeBot.Scheduling;

namespace PromoCodeBot.Storage;

public enum SubscriptionFormat
{
    Text,
    Link
}

public enum SubscriptionCatalogStatus
{
    WaitingForFirstCheck,
    NoActiveCodes,
    HasActiveCodes
}

public enum DeliveryKind
{
    Welcome,
    NewCodes
}

public sealed record Subscription(long Id, long ChatId, string PairId, SubscriptionFormat Format);
public sealed record SubscriptionResult(Subscription Subscription, bool Created, SubscriptionCatalogStatus CatalogStatus);
public sealed record DeliveryCode(string Key, long AppearanceId);
public sealed record PendingDelivery(
    long Id, Subscription Subscription, DeliveryKind Kind, long? BatchId, int PartNumber, IReadOnlyList<DeliveryCode> Codes);
public sealed record HourlyDeliveryGroup(Subscription Subscription, IReadOnlyList<PendingDelivery> Deliveries);

public sealed partial class PromoCodeStore
{
    /// <summary>Создаёт подписку и ставит приветственную отправку в очередь в рамках одной транзакции.</summary>
    public SubscriptionResult Subscribe(long chatId, string pairId, SubscriptionFormat format)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var insert = transaction.Command(
            """
            INSERT INTO subscriptions (chat_id, pair_id, format) VALUES ($chat, $pair, $format)
            ON CONFLICT (chat_id, pair_id) DO NOTHING;
            """, ("$chat", chatId), ("$pair", pairId), ("$format", StoreFormat(format)));
        var created = insert.ExecuteNonQuery() == 1;
        var subscription = ReadSubscriptions(transaction, chatId, pairId).Single();

        var now = timeProvider.GetUtcNow();
        var (lastSuccess, _) = ReadCatalogMetadata(transaction, pairId);
        var codes = ReadCurrentCodes(transaction, pairId)
            .Where(entry => entry.Code.IsActiveAt(now))
            .Select(entry => new DeliveryCode(entry.Code.Key, entry.AppearanceId ??
                throw new InvalidDataException($"No appearance batch for active code {entry.Code.Key}."))).ToArray();
        if (created && codes.Length > 0 && !IsDeliveryBlocked(transaction, chatId))
        {
            EnqueueWelcome(transaction, subscription, now, codes);
        }

        var status = codes.Length > 0 ? SubscriptionCatalogStatus.HasActiveCodes :
            lastSuccess is null ? SubscriptionCatalogStatus.WaitingForFirstCheck : SubscriptionCatalogStatus.NoActiveCodes;
        transaction.Commit();
        if (created && codes.Length > 0)
        {
            SignalDeliveryChange();
        }

        return new SubscriptionResult(subscription, created, status);
    }

    /// <summary>Возвращает все подписки чата, включая выбранный формат получения кодов.</summary>
    public IReadOnlyList<Subscription> GetSubscriptions(long chatId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadSubscriptions(transaction, chatId);
    }

    /// <summary>Меняет формат конкретной подписки только при совпадении чата, пары и её идентификатора.</summary>
    public bool ChangeFormat(long chatId, string pairId, long subscriptionId, SubscriptionFormat format)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = transaction.Command(
            "UPDATE subscriptions SET format = $format WHERE chat_id = $chat AND pair_id = $pair AND id = $id;",
            ("$format", StoreFormat(format)), ("$chat", chatId), ("$pair", pairId), ("$id", subscriptionId));
        var changed = command.ExecuteNonQuery() == 1;
        transaction.Commit();
        return changed;
    }

    /// <summary>Удаляет указанную подписку; связанные задания доставки удаляются ограничениями базы данных.</summary>
    public bool Unsubscribe(long chatId, string pairId, long subscriptionId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = transaction.Command(
            "DELETE FROM subscriptions WHERE chat_id = $chat AND pair_id = $pair AND id = $id;",
            ("$chat", chatId), ("$pair", pairId), ("$id", subscriptionId));
        var removed = command.ExecuteNonQuery() == 1;
        if (removed)
        {
            PruneBatches(transaction, pairId);
        }

        transaction.Commit();
        return removed;
    }

    /// <summary>Удаляет подписки, настройки уведомлений и связанные доставки указанного чата.</summary>
    internal void DeleteChatData(long chatId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var subscriptions = ReadSubscriptions(transaction, chatId);
        using var command = transaction.Command(
            """
            DELETE FROM subscriptions WHERE chat_id = $chat;
            DELETE FROM notification_hours WHERE chat_id = $chat;
            DELETE FROM delivery_chat_state WHERE chat_id = $chat;
            """, ("$chat", chatId));
        command.ExecuteNonQuery();

        foreach (var subscription in subscriptions)
        {
            PruneBatches(transaction, subscription.PairId);
        }

        transaction.Commit();
        SignalDeliveryChange();
    }

    /// <summary>Выбирает готовые немедленные отправки и отправки с истёкшей задержкой повтора.</summary>
    public IReadOnlyList<PendingDelivery> GetDueImmediateDeliveries(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        return ReadDueDeliveries(hourly: false, timeProvider.GetUtcNow(), limit);
    }

    /// <summary>Группирует готовые почасовые отправки по подписке для объединения сообщений.</summary>
    public IReadOnlyList<HourlyDeliveryGroup> GetDueHourlyDeliveries(DateTimeOffset through) =>
        EnumerateHourlyDeliveries(through).ToArray();

    internal IEnumerable<HourlyDeliveryGroup> EnumerateHourlyDeliveries(DateTimeOffset through)
    {
        long after = 0;
        while (true)
        {
            var page = ReadDueDeliveries(hourly: true, through, limit: -1, after);
            if (page.Count == 0)
            {
                yield break;
            }

            foreach (var group in page.GroupBy(job => job.Subscription))
            {
                after = Math.Max(after, group.Key.Id);
                yield return new HourlyDeliveryGroup(group.Key, group.ToArray());
            }
        }
    }

    // Почасовая выборка не включает задания с отложенным повтором: они отправляются по обычному расписанию повтора.
    private IReadOnlyList<PendingDelivery> ReadDueDeliveries(bool hourly, DateTimeOffset through, int limit, long after = 0)
    {
        var page = hourly ? """
            AND q.subscription_id IN (
                SELECT DISTINCT h.subscription_id FROM delivery_queue h
                WHERE h.subscription_id > $after AND h.state = 'pending'
                    AND h.hourly = 1 AND h.retry_after_utc IS NULL AND h.available_utc <= $through
                    AND NOT EXISTS (SELECT 1 FROM delivery_plan_jobs j WHERE j.job_id = h.id)
                ORDER BY h.subscription_id LIMIT 64)
            """ : "";
        var (lane, due) = hourly
            ? ("q.hourly = 1 AND q.retry_after_utc IS NULL", "q.available_utc")
            : ("(q.hourly = 0 OR q.retry_after_utc IS NOT NULL)", "COALESCE(q.retry_after_utc, q.available_utc)");
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = transaction.Command(
            $"""
            SELECT s.id, s.chat_id, s.pair_id, s.format, q.id, q.kind, q.batch_id, q.part_number, q.codes
            FROM delivery_queue q JOIN subscriptions s ON s.id = q.subscription_id
            WHERE q.state = 'pending' AND {lane} AND {due} <= $through {page}
                AND NOT EXISTS (SELECT 1 FROM delivery_plan_jobs j WHERE j.job_id = q.id)
            ORDER BY {due}, q.id LIMIT $limit;
            """, ("$through", through.UtcTicks), ("$limit", limit));
        if (hourly)
        {
            command.Parameters.AddWithValue("$after", after);
        }
        using var reader = command.ExecuteReader();
        var deliveries = new List<PendingDelivery>();
        while (reader.Read())
        {
            var kind = reader.GetString(5) == "welcome" ? DeliveryKind.Welcome : DeliveryKind.NewCodes;
            deliveries.Add(new PendingDelivery(reader.GetInt64(4), ReadSubscription(reader), kind,
                reader.IsDBNull(6) ? null : reader.GetInt64(6), reader.GetInt32(7),
                JsonSerializer.Deserialize<DeliveryCode[]>(reader.GetString(8), StoredJson)!));
        }

        return deliveries;
    }

    private static List<Subscription> ReadSubscriptions(SqliteTransaction transaction, long chatId, string? pairId = null)
    {
        using var command = transaction.Command(
            """
            SELECT id, chat_id, pair_id, format FROM subscriptions
            WHERE chat_id = $chat AND ($pair IS NULL OR pair_id = $pair) ORDER BY pair_id;
            """, ("$chat", chatId), ("$pair", pairId));
        using var reader = command.ExecuteReader();
        var subscriptions = new List<Subscription>();
        while (reader.Read())
        {
            subscriptions.Add(ReadSubscription(reader));
        }

        return subscriptions;
    }

    private static Subscription ReadSubscription(SqliteDataReader reader) =>
        new(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2),
            reader.GetString(3) == "text" ? SubscriptionFormat.Text : SubscriptionFormat.Link);

    private static string StoreFormat(SubscriptionFormat format) => format switch
    {
        SubscriptionFormat.Text => "text",
        SubscriptionFormat.Link => "link",
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };

    private static void EnqueueWelcome(
        SqliteTransaction transaction, Subscription subscription, DateTimeOffset now, DeliveryCode[] codes)
    {
        using var command = transaction.Command(
            """
            INSERT INTO delivery_queue (pair_id, subscription_id, kind, part_number, codes, state, available_utc)
            VALUES ($pair, $subscription, 'welcome', 1, $codes, 'pending', $now);
            """, ("$pair", subscription.PairId), ("$subscription", subscription.Id),
            ("$codes", JsonSerializer.Serialize(codes, StoredJson)), ("$now", now.UtcTicks));
        command.ExecuteNonQuery();
    }

    private int EnqueueBatch(
        SqliteTransaction transaction, string pairId, long id, DateTimeOffset now, DeliveryCode[] codes)
    {
        var dueByHour = Enumerable.Range(0, 24).Select(hour => NotificationDueAt(now, hour).UtcTicks);
        using var insert = transaction.Command(
            """
            INSERT INTO delivery_queue (pair_id, subscription_id, kind, batch_id, part_number, codes, state, available_utc, hourly)
            SELECT s.pair_id, s.id, 'new', $batch, 1, $codes, 'pending',
                   COALESCE(json_extract($due, '$[' || h.local_hour || ']'), $now), h.local_hour IS NOT NULL
            FROM subscriptions s LEFT JOIN notification_hours h ON h.chat_id = s.chat_id
            WHERE s.pair_id = $pair
                AND NOT EXISTS (SELECT 1 FROM delivery_chat_state d WHERE d.chat_id = s.chat_id AND d.blocked = 1)
            ORDER BY s.id;
            """, ("$batch", id), ("$codes", JsonSerializer.Serialize(codes, StoredJson)),
            ("$pair", pairId), ("$due", JsonSerializer.Serialize(dueByHour)), ("$now", now.UtcTicks));
        return insert.ExecuteNonQuery();
    }

    private DateTimeOffset NotificationDueAt(DateTimeOffset now, int? localHour) =>
        localHour is { } hour ? DailyTime.AtOrAfter(now, new TimeOnly(hour, 0), timeZone) : now;
}
