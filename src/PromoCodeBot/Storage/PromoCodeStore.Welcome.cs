using System.Text.Json;
using PromoCodeBot.Catalog;

namespace PromoCodeBot.Storage;

public sealed record WelcomeDelivery(long Id, long SubscriptionId, SubscriptionFormat Format, IReadOnlyList<PromoCode> Codes);

public sealed partial class PromoCodeStore
{
    public WelcomeDelivery? GetPendingWelcome(Subscription subscription)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = transaction.Command(
            """
            SELECT s.id, s.chat_id, s.pair_id, s.format, q.id, q.codes
            FROM delivery_queue q JOIN subscriptions s ON s.id = q.subscription_id
            WHERE s.id = $subscription AND s.chat_id = $chat AND s.pair_id = $pair
                AND q.kind = 'welcome' AND q.state = 'pending' AND q.retry_after_utc IS NULL
                AND q.available_utc <= $now AND q.part_number = 1;
            """, ("$subscription", subscription.Id), ("$chat", subscription.ChatId), ("$pair", subscription.PairId),
            ("$now", timeProvider.GetUtcNow().UtcTicks));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        var currentSubscription = ReadSubscription(reader);
        var id = reader.GetInt64(4);
        var queued = JsonSerializer.Deserialize<DeliveryCode[]>(reader.GetString(5), StoredJson)!;
        reader.Close();

        var table = SqliteDatabase.CodesTable(transaction, subscription.PairId);
        var current = ReadCurrentCodes(transaction, subscription.PairId, table)
            .ToDictionary(entry => entry.Code.Key, StringComparer.OrdinalIgnoreCase);
        var now = timeProvider.GetUtcNow();
        var codes = new List<PromoCode>(queued.Length);
        foreach (var planned in queued)
        {
            if (current.TryGetValue(planned.Key, out var actual) && actual.AppearanceId == planned.AppearanceId &&
                actual.Code.IsActiveAt(now))
            {
                codes.Add(actual.Code);
            }
        }

        return new WelcomeDelivery(id, currentSubscription.Id, currentSubscription.Format, codes);
    }

    public void CompleteWelcome(WelcomeDelivery delivery)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = transaction.Command(
            """
            UPDATE delivery_queue SET state = 'delivered'
            WHERE id = $id AND subscription_id = $subscription AND kind = 'welcome' AND state = 'pending';
            """, ("$id", delivery.Id), ("$subscription", delivery.SubscriptionId));
        command.ExecuteNonQuery();
        transaction.Commit();
    }
}
