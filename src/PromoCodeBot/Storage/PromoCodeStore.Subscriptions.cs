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

public sealed partial class PromoCodeStore
{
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
        var codes = ReadCurrentCodes(transaction, pairId, SqliteDatabase.CodesTable(transaction, pairId))
            .Where(entry => entry.Code.IsActiveAt(now))
            .Select(entry => new DeliveryCode(entry.Code.Key, entry.AppearanceId ??
                throw new InvalidDataException($"No appearance batch for active code {entry.Code.Key}."))).ToArray();
        if (created && codes.Length > 0)
        {
            EnqueueWelcome(transaction, subscription, now, codes);
        }

        var status = codes.Length > 0 ? SubscriptionCatalogStatus.HasActiveCodes :
            lastSuccess is null ? SubscriptionCatalogStatus.WaitingForFirstCheck : SubscriptionCatalogStatus.NoActiveCodes;
        transaction.Commit();
        return new SubscriptionResult(subscription, created, status);
    }

    public IReadOnlyList<Subscription> GetSubscriptions(long chatId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadSubscriptions(transaction, chatId);
    }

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
            PruneBatches(transaction, pairId, SqliteDatabase.CodesTable(transaction, pairId));
        }

        transaction.Commit();
        return removed;
    }

    public IReadOnlyList<PendingDelivery> GetDueDeliveries(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = transaction.Command(
            """
            SELECT s.id, s.chat_id, s.pair_id, s.format, q.id, q.kind, q.batch_id, q.part_number, q.codes
            FROM delivery_queue q JOIN subscriptions s ON s.id = q.subscription_id
            WHERE q.state = 'pending' AND q.available_utc <= $now AND q.next_attempt_utc <= $now
            ORDER BY MAX(q.available_utc, q.next_attempt_utc), q.id LIMIT $limit;
            """, ("$now", timeProvider.GetUtcNow().UtcTicks), ("$limit", limit));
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
            INSERT INTO delivery_queue (pair_id, subscription_id, kind, part_number, codes, state, available_utc, next_attempt_utc)
            VALUES ($pair, $subscription, 'welcome', 1, $codes, 'pending', $now, $now);
            """, ("$pair", subscription.PairId), ("$subscription", subscription.Id),
            ("$codes", JsonSerializer.Serialize(codes, StoredJson)), ("$now", now.UtcTicks));
        command.ExecuteNonQuery();
    }

    private void EnqueueBatch(
        SqliteTransaction transaction, string pairId, long id, DateTimeOffset now, DeliveryCode[] codes)
    {
        var recipients = new List<(long SubscriptionId, DateTimeOffset DueAt)>();
        using (var select = transaction.Command(
            """
            SELECT s.id, p.local_time_ticks FROM subscriptions s
            LEFT JOIN notification_preferences p ON p.chat_id = s.chat_id
            WHERE s.pair_id = $pair ORDER BY s.id;
            """, ("$pair", pairId)))
        using (var reader = select.ExecuteReader())
        {
            while (reader.Read())
            {
                var time = reader.IsDBNull(1) ? (TimeOnly?)null : new TimeOnly(reader.GetInt64(1));
                recipients.Add((reader.GetInt64(0), NotificationDueAt(now, time)));
            }
        }

        using var insert = transaction.Command(
            """
            INSERT INTO delivery_queue (pair_id, subscription_id, kind, batch_id, part_number, codes, state, available_utc, next_attempt_utc)
            VALUES ($pair, $subscription, 'new', $batch, 1, $codes, 'pending', $due, $now);
            """, ("$batch", id), ("$codes", JsonSerializer.Serialize(codes, StoredJson)),
            ("$pair", pairId), ("$subscription", 0L), ("$due", 0L), ("$now", now.UtcTicks));
        foreach (var (subscriptionId, dueAt) in recipients)
        {
            insert.Parameters["$subscription"].Value = subscriptionId;
            insert.Parameters["$due"].Value = dueAt.UtcTicks;
            insert.ExecuteNonQuery();
        }
    }

    private DateTimeOffset NotificationDueAt(DateTimeOffset now, TimeOnly? localTime) =>
        localTime is { } time ? DailyTime.AtOrAfter(now, time, timeZone) : now;
}
