using Microsoft.Data.Sqlite;

namespace PromoCodeBot.Storage;

public sealed partial class PromoCodeStore
{
    public TimeOnly? GetNotificationTime(long chatId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadNotificationTime(transaction, chatId);
    }

    public bool SetNotificationTime(long chatId, TimeOnly? localTime)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (ReadNotificationTime(transaction, chatId) == localTime)
        {
            return false;
        }

        using var save = localTime is { } time
            ? transaction.Command(
                """
                INSERT INTO notification_preferences (chat_id, local_time_ticks) VALUES ($chat, $time)
                ON CONFLICT (chat_id) DO UPDATE SET local_time_ticks = excluded.local_time_ticks;
                """, ("$chat", chatId), ("$time", time.Ticks))
            : transaction.Command("DELETE FROM notification_preferences WHERE chat_id = $chat;", ("$chat", chatId));
        save.ExecuteNonQuery();

        using var reschedule = transaction.Command(
            """
            UPDATE delivery_queue SET available_utc = $due
            WHERE kind = 'new' AND state = 'pending'
                AND subscription_id IN (SELECT id FROM subscriptions WHERE chat_id = $chat);
            """, ("$chat", chatId), ("$due", NotificationDueAt(timeProvider.GetUtcNow(), localTime).UtcTicks));
        reschedule.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }

    private static TimeOnly? ReadNotificationTime(SqliteTransaction transaction, long chatId)
    {
        using var command = transaction.Command(
            "SELECT local_time_ticks FROM notification_preferences WHERE chat_id = $chat;", ("$chat", chatId));
        return command.ExecuteScalar() is long ticks ? new TimeOnly(ticks) : null;
    }
}
