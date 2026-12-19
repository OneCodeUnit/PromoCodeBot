using Microsoft.Data.Sqlite;

namespace PromoCodeBot.Storage;

public sealed partial class PromoCodeStore
{
    /// <summary>Возвращает локальный час рассылки либо null, если уведомления отправляются сразу.</summary>
    public int? GetNotificationHour(long chatId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadNotificationHour(transaction, chatId);
    }

    /// <summary>Сохраняет или удаляет выбранный локальный час рассылки и обновляет ожидающие доставки.</summary>
    public bool SetNotificationHour(long chatId, int? localHour)
    {
        if (localHour is < 0 or > 23)
        {
            throw new ArgumentOutOfRangeException(nameof(localHour));
        }

        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (ReadNotificationHour(transaction, chatId) == localHour)
        {
            return false;
        }

        using var save = localHour is { } hour
            ? transaction.Command(
                """
                INSERT INTO notification_hours (chat_id, local_hour) VALUES ($chat, $hour)
                ON CONFLICT (chat_id) DO UPDATE SET local_hour = excluded.local_hour;
                """, ("$chat", chatId), ("$hour", hour))
            : transaction.Command("DELETE FROM notification_hours WHERE chat_id = $chat;", ("$chat", chatId));
        save.ExecuteNonQuery();

        using var reschedule = transaction.Command(
            """
            UPDATE delivery_plans SET next_attempt_utc = $due
            WHERE next_part = 0 AND failures = 0
                AND subscription_id IN (SELECT id FROM subscriptions WHERE chat_id = $chat)
                AND EXISTS (SELECT 1 FROM delivery_plan_jobs j JOIN delivery_queue q ON q.id = j.job_id
                            WHERE j.plan_id = delivery_plans.id AND q.kind = 'new' AND q.retry_after_utc IS NULL);

            UPDATE delivery_queue SET available_utc = $due, hourly = $hourly
            WHERE kind = 'new' AND state = 'pending' AND retry_after_utc IS NULL
                AND subscription_id IN (SELECT id FROM subscriptions WHERE chat_id = $chat)
                AND NOT EXISTS (SELECT 1 FROM delivery_plan_jobs j WHERE j.job_id = delivery_queue.id);
            """, ("$chat", chatId), ("$hourly", localHour.HasValue),
            ("$due", NotificationDueAt(timeProvider.GetUtcNow(), localHour).UtcTicks));
        reschedule.ExecuteNonQuery();
        transaction.Commit();
        SignalDeliveryChange();
        return true;
    }

    private static int? ReadNotificationHour(SqliteTransaction transaction, long chatId)
    {
        using var command = transaction.Command(
            "SELECT local_hour FROM notification_hours WHERE chat_id = $chat;", ("$chat", chatId));
        return command.ExecuteScalar() is long hour ? (int)hour : null;
    }
}
