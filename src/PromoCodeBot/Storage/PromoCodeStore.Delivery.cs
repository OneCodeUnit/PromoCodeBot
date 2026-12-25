using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using PromoCodeBot.Catalog;

namespace PromoCodeBot.Storage;

internal sealed record DeliveryItem(DeliveryCode Identity, PromoCode Code);
internal sealed record DeliveryFragment(DeliveryCode Identity, string Text, string Link);
internal sealed record DeliveryDraft(string Heading, DeliveryFragment[][] Parts);
internal sealed record DeliverySlot(long Id, DateTimeOffset DueAt);
internal sealed record DeliveryPart(long PlanId, Subscription Subscription, int Index, int Count, int Failures, string? Html);

public sealed partial class PromoCodeStore
{
    private readonly Channel<bool> deliveryChanges = Channel.CreateBounded<bool>(1);

    internal void SignalDeliveryChange() => deliveryChanges.Writer.TryWrite(true);

    internal bool TakeDeliveryChange() => deliveryChanges.Reader.TryRead(out _);

    internal async Task<bool> WaitForDeliveryChangeAsync(DateTimeOffset? dueAt, CancellationToken token)
    {
        if (dueAt is not { } due)
        {
            await deliveryChanges.Reader.ReadAsync(token);
            return true;
        }

        var delay = due - timeProvider.GetUtcNow();
        if (delay <= TimeSpan.Zero)
        {
            return false;
        }

        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
        var signal = deliveryChanges.Reader.ReadAsync(waiting.Token).AsTask();
        var timer = Task.Delay(delay, timeProvider, waiting.Token);
        var completed = await Task.WhenAny(signal, timer);
        await waiting.CancelAsync();
        await completed;
        token.ThrowIfCancellationRequested();
        return signal.IsCompletedSuccessfully;
    }

    internal void PlanDelivery(IReadOnlyList<PendingDelivery> group,
        Func<DeliveryKind, IReadOnlyList<DeliveryItem>, DeliveryDraft> render)
    {
        if (group.Count == 0)
        {
            return;
        }

        var first = group[0];
        using var connection = database.Open();
        while (true)
        {
            (List<long> Jobs, DeliveryItem[] Items) snapshot;
            using (var read = connection.BeginTransaction(deferred: true))
            {
                snapshot = ReadPlanInput(read, group);
            }

            if (snapshot.Jobs.Count == 0)
            {
                return;
            }

            var payload = snapshot.Items.Length == 0 ? null :
                JsonSerializer.Serialize(render(first.Kind, snapshot.Items), StoredJson);
            using var transaction = connection.BeginTransaction(deferred: false);
            var (jobs, items) = ReadPlanInput(transaction, group);
            if (!jobs.SequenceEqual(snapshot.Jobs) || !SameItems(items, snapshot.Items))
            {
                continue;
            }

            SavePlan(transaction, first, jobs, payload);
            transaction.Commit();
            return;
        }
    }

    private (List<long>, DeliveryItem[]) ReadPlanInput(SqliteTransaction transaction, IReadOnlyList<PendingDelivery> group)
    {
        var first = group[0];
        if (IsDeliveryBlocked(transaction, first.Subscription.ChatId))
        {
            return ([], []);
        }

        var now = timeProvider.GetUtcNow();
        using var select = transaction.Command(
            """
            SELECT q.id, q.codes FROM delivery_queue q
            JOIN subscriptions s ON s.id = q.subscription_id
            WHERE q.id IN (SELECT value FROM json_each($ids)) AND s.id = $subscription
                AND s.chat_id = $chat AND s.game_id = $pair AND q.kind = $kind
                AND q.state = 'pending' AND COALESCE(q.retry_after_utc, q.available_utc) <= $now
                AND NOT EXISTS (SELECT 1 FROM delivery_plan_jobs j WHERE j.job_id = q.id)
            ORDER BY q.available_utc, q.id;
            """, ("$ids", JsonSerializer.Serialize(group.Select(job => job.Id))), ("$subscription", first.Subscription.Id),
            ("$chat", first.Subscription.ChatId), ("$pair", first.Subscription.GameId), ("$now", now.UtcTicks),
            ("$kind", first.Kind == DeliveryKind.Welcome ? "welcome" : "new"));
        var jobs = new List<long>();
        var plannedCodes = new List<DeliveryCode>();
        using (var reader = select.ExecuteReader())
        {
            while (reader.Read())
            {
                jobs.Add(reader.GetInt64(0));
                plannedCodes.AddRange(JsonSerializer.Deserialize<DeliveryCode[]>(reader.GetString(1), StoredJson)!);
            }
        }

        if (jobs.Count == 0)
        {
            return ([], []);
        }

        var current = ReadActiveDeliverableCodes(transaction, first.Subscription.GameId, now);
        var items = plannedCodes.Distinct().Where(current.ContainsKey)
            .Select(identity => new DeliveryItem(identity, current[identity])).ToArray();
        return (jobs, items);
    }

    private static bool SameItems(DeliveryItem[] items, DeliveryItem[] previous) =>
        items.Length == previous.Length && items.Zip(previous).All(pair =>
            pair.First.Identity == pair.Second.Identity &&
            pair.First.Code.Rewards.SequenceEqual(pair.Second.Code.Rewards) &&
            pair.First.Code.Sources.SequenceEqual(pair.Second.Code.Sources) &&
            (pair.First.Code with { Rewards = pair.Second.Code.Rewards, Sources = pair.Second.Code.Sources }) == pair.Second.Code);

    private void SavePlan(SqliteTransaction transaction, PendingDelivery first, List<long> jobs, string? payload)
    {
        if (payload is null)
        {
            using var finish = transaction.Command(
                "UPDATE delivery_queue SET state = 'delivered' WHERE id IN (SELECT value FROM json_each($ids));",
                ("$ids", JsonSerializer.Serialize(jobs)));
            finish.ExecuteNonQuery();
            PruneBatches(transaction, first.Subscription.GameId);
        }
        else
        {
            using var save = transaction.Command(
                "INSERT INTO delivery_payloads(body) VALUES ($payload) ON CONFLICT(body) DO NOTHING;", ("$payload", payload));
            save.ExecuteNonQuery();
            using var insert = transaction.Command(
                """
                INSERT INTO delivery_plans (subscription_id, payload_id, next_attempt_utc)
                SELECT $subscription, id, $now FROM delivery_payloads WHERE body = $payload RETURNING id;
                """, ("$subscription", first.Subscription.Id), ("$payload", payload),
                ("$now", timeProvider.GetUtcNow().UtcTicks));
            var id = (long)insert.ExecuteScalar()!;
            using var attach = transaction.Command(
                """
                INSERT INTO delivery_plan_jobs (job_id, plan_id)
                SELECT value, $plan FROM json_each($ids);
                """, ("$plan", id), ("$ids", JsonSerializer.Serialize(jobs)));
            attach.ExecuteNonQuery();
        }
    }

    internal const string ReadyPlanSql = """
        SELECT p.id, p.next_attempt_utc, MAX(p.next_attempt_utc, COALESCE(d.next_send_utc, 0),
            (SELECT telegram_retry_after_utc FROM schedule_settings WHERE id = 1))
        FROM delivery_plans p INDEXED BY delivery_plan_due
        JOIN subscriptions s ON s.id = p.subscription_id
        LEFT JOIN delivery_chat_state d ON d.chat_id = s.chat_id
        WHERE p.next_attempt_utc <= $now AND COALESCE(d.blocked, 0) = 0
        ORDER BY p.next_attempt_utc, p.id LIMIT 1;
        """;

    internal DeliverySlot? GetNextDeliveryPlan()
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        // Для готовой очереди достаточно первого доступного плана в порядке индекса.
        using (var ready = transaction.Command(ReadyPlanSql, ("$now", timeProvider.GetUtcNow().UtcTicks)))
        using (var row = ready.ExecuteReader())
        {
            if (row.Read() && row.GetInt64(1) == row.GetInt64(2))
            {
                return new DeliverySlot(row.GetInt64(0), row.ReadUtc(1));
            }
        }

        // Если первый план отложен, учитываем все ограничения и порядок при равных сроках.
        using var command = transaction.Command(
            """
            SELECT p.id, MAX(p.next_attempt_utc, COALESCE(d.next_send_utc, 0),
                             (SELECT telegram_retry_after_utc FROM schedule_settings WHERE id = 1)) AS due
            FROM delivery_plans p JOIN subscriptions s ON s.id = p.subscription_id
            LEFT JOIN delivery_chat_state d ON d.chat_id = s.chat_id
            WHERE COALESCE(d.blocked, 0) = 0 ORDER BY due, p.id LIMIT 1;
            """);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new DeliverySlot(reader.GetInt64(0), reader.ReadUtc(1)) : null;
    }

    internal DateTimeOffset? GetNextUnplannedImmediateDelivery()
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = transaction.Command(
            """
            SELECT MIN(COALESCE(retry_after_utc, available_utc))
            FROM delivery_queue q
            WHERE q.state = 'pending' AND (q.hourly = 0 OR q.retry_after_utc IS NOT NULL)
                AND NOT EXISTS (SELECT 1 FROM delivery_plan_jobs j WHERE j.job_id = q.id);
            """);
        return command.ExecuteScalar() is long ticks ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
    }

    internal DeliveryPart? GetDeliveryPart(long planId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var now = timeProvider.GetUtcNow();
        using var command = transaction.Command(
            """
            SELECT s.id, s.chat_id, s.game_id, s.format, content.body, p.next_part, p.failures
            FROM delivery_plans p JOIN subscriptions s ON s.id = p.subscription_id
            LEFT JOIN delivery_chat_state d ON d.chat_id = s.chat_id
            JOIN delivery_payloads content ON content.id = p.payload_id
            WHERE p.id = $id AND p.next_attempt_utc <= $now
                AND COALESCE(d.next_send_utc, 0) <= $now AND COALESCE(d.blocked, 0) = 0;
            """, ("$id", planId), ("$now", now.UtcTicks));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        var subscription = ReadSubscription(reader);
        var draft = JsonSerializer.Deserialize<DeliveryDraft>(reader.GetString(4), StoredJson)!;
        var index = reader.GetInt32(5);
        var failures = reader.GetInt32(6);
        reader.Close();
        var current = ReadActiveDeliverableCodes(transaction, subscription.GameId, now);
        var fragments = draft.Parts[index].Where(fragment => current.ContainsKey(fragment.Identity))
            .Select(fragment => subscription.Format == SubscriptionFormat.Link ? fragment.Link : fragment.Text).ToArray();
        var html = fragments.Length > 0 ? draft.Heading + "\n\n" + string.Join("\n\n", fragments) : null;
        return new DeliveryPart(planId, subscription, index, draft.Parts.Length, failures, html);
    }

    internal void CompleteDeliveryPart(DeliveryPart part, DateTimeOffset? nextChatSend, bool rejected = false)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        ApplyChatCooldown(transaction, part.Subscription, nextChatSend);
        if (part.Index + 1 == part.Count)
        {
            FinishDeliveryPlan(transaction, part, rejected ? "cancelled" : "delivered");
        }
        else
        {
            using var command = transaction.Command(
                "UPDATE delivery_plans SET next_part = next_part + 1, failures = 0 WHERE id = $id AND next_part = $part;",
                ("$id", part.PlanId), ("$part", part.Index));
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    internal void RetryDeliveryPart(DeliveryPart part, DateTimeOffset retryAt, DateTimeOffset nextChatSend, bool global = false)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        ApplyChatCooldown(transaction, part.Subscription, nextChatSend);
        if (global)
        {
            using var pause = transaction.Command(
                "UPDATE schedule_settings SET telegram_retry_after_utc = MAX(telegram_retry_after_utc, $retry) WHERE id = 1;",
                ("$retry", retryAt.UtcTicks));
            pause.ExecuteNonQuery();
        }

        using var command = transaction.Command(
            """
            UPDATE delivery_plans SET failures = failures + 1, next_attempt_utc = $retry
            WHERE id = $id AND next_part = $part;
            """, ("$retry", retryAt.UtcTicks), ("$id", part.PlanId), ("$part", part.Index));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    internal void CancelDeliveryPlan(DeliveryPart part, DateTimeOffset nextChatSend)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        ApplyChatCooldown(transaction, part.Subscription, nextChatSend);
        FinishDeliveryPlan(transaction, part, "cancelled");
        transaction.Commit();
    }

    internal void CancelUnplannedDeliveries(IReadOnlyList<PendingDelivery> jobs)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = transaction.Command(
            """
            UPDATE delivery_queue SET state = 'cancelled'
            WHERE state = 'pending' AND id IN (SELECT value FROM json_each($ids))
                AND NOT EXISTS (SELECT 1 FROM delivery_plan_jobs j WHERE j.job_id = delivery_queue.id);
            """, ("$ids", JsonSerializer.Serialize(jobs.Select(job => job.Id))));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    internal bool BlockDeliveries(Subscription subscription)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var block = transaction.Command(
            """
            INSERT INTO delivery_chat_state (chat_id, blocked, next_send_utc)
            SELECT chat_id, 1, 0 FROM subscriptions WHERE id = $subscription
            ON CONFLICT (chat_id) DO UPDATE SET blocked = 1;
            """, ("$subscription", subscription.Id));
        if (block.ExecuteNonQuery() == 0)
        {
            return false;
        }

        using var command = transaction.Command(
            """
            UPDATE delivery_queue SET state = 'cancelled'
            WHERE state = 'pending' AND subscription_id IN (SELECT id FROM subscriptions WHERE chat_id = $chat);
            DELETE FROM delivery_plans WHERE subscription_id IN (SELECT id FROM subscriptions WHERE chat_id = $chat);
            """, ("$chat", subscription.ChatId));
        command.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }

    internal void UnblockDeliveries(long chatId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = transaction.Command("UPDATE delivery_chat_state SET blocked = 0 WHERE chat_id = $chat;", ("$chat", chatId));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private static Dictionary<DeliveryCode, PromoCode> ReadActiveDeliverableCodes(
        SqliteTransaction transaction, string gameId, DateTimeOffset now) =>
        ReadCurrentCodes(transaction, gameId, now)
            .Where(entry => entry.AppearanceId is not null)
            .ToDictionary(entry => new DeliveryCode(entry.Code.Key, entry.AppearanceId!.Value), entry => entry.Code);

    private static void FinishDeliveryPlan(SqliteTransaction transaction, DeliveryPart part, string state)
    {
        using var command = transaction.Command(
            """
            UPDATE delivery_queue SET state = $state
            WHERE id IN (SELECT j.job_id FROM delivery_plan_jobs j
                JOIN delivery_plans p ON p.id = j.plan_id WHERE p.id = $id AND p.next_part = $part);
            DELETE FROM delivery_plans WHERE id = $id AND next_part = $part;
            """, ("$state", state), ("$id", part.PlanId), ("$part", part.Index));
        command.ExecuteNonQuery();
        PruneBatches(transaction, part.Subscription.GameId);
    }

    private static bool IsDeliveryBlocked(SqliteTransaction transaction, long chatId)
    {
        using var command = transaction.Command("SELECT blocked FROM delivery_chat_state WHERE chat_id = $chat;", ("$chat", chatId));
        return command.ExecuteScalar() is 1L;
    }

    private static void ApplyChatCooldown(SqliteTransaction transaction, Subscription subscription, DateTimeOffset? nextSend)
    {
        if (nextSend is not { } next)
        {
            return;
        }

        using var command = transaction.Command(
            """
            INSERT INTO delivery_chat_state (chat_id, next_send_utc)
            SELECT chat_id, $next FROM subscriptions WHERE id = $subscription
            ON CONFLICT (chat_id) DO UPDATE SET next_send_utc = MAX(delivery_chat_state.next_send_utc, excluded.next_send_utc);
            """, ("$subscription", subscription.Id), ("$next", next.UtcTicks));
        command.ExecuteNonQuery();
    }
}
