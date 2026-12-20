using System.Text.Json;
using Microsoft.Data.Sqlite;
using PromoCodeBot.Catalog;

namespace PromoCodeBot.Storage;

public sealed record CatalogView(
    DateTimeOffset? LastSuccessfulAt,
    string? AlternativeCodesNote,
    IReadOnlyList<PromoCode> ActiveCodes,
    IReadOnlyList<PromoCode> ExpiredLivestreamCodes);

public sealed record BatchView(long Id, DateTimeOffset DetectedAt, IReadOnlyList<PromoCode> ActiveCodes);

public sealed partial class PromoCodeStore
{
    private static readonly JsonSerializerOptions StoredJson = new() { IgnoreReadOnlyProperties = true };

    /// <summary>Атомарно заменяет снимок каталога, фиксирует новые коды и ставит уведомления в очередь.</summary>
    /// <returns><see langword="false"/>, если уже записана более новая попытка и снимок устарел.</returns>
    public bool ApplySnapshot(string pairId, DateOnly cycle, int attempt, PromoCodeSnapshot snapshot,
        bool isFallback = false, DateTimeOffset? retryAfter = null)
    {
        ValidateAttempt(attempt);
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (!CanRecordAttempt(ReadLatestCheck(transaction, pairId), cycle, attempt))
        {
            logger?.LogInformation("SQLite ignored an obsolete snapshot for {PairId}, cycle {CycleDate}, attempt {Attempt}.",
                pairId, cycle, attempt);
            return false;
        }

        var now = timeProvider.GetUtcNow();
        var metadata = ReadCatalogMetadata(transaction, pairId);
        var previous = ReadCurrentCodes(transaction, pairId)
            .ToDictionary(entry => entry.Code.Key, StringComparer.OrdinalIgnoreCase);
        if (isFallback)
        {
            // Резервный список может быть неполным. Отсутствие кода в нём не означает отзыв.
            var changes = snapshot.Codes.Where(code => code.IsActiveAt(now) &&
                (!previous.TryGetValue(code.Key, out var old) ||
                 (!old.Code.IsActiveAt(now) && code.ExpiresAt is { } expiry &&
                  (old.Code.ExpiresAt is null || expiry > old.Code.ExpiresAt)))).ToArray();
            var changedKeys = changes.Select(code => code.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            PromoCode[] merged = [.. changes, .. previous.Values.Select(entry => entry.Code)
                .Where(code => !changedKeys.Contains(code.Key))];
            var budget = new CatalogBudget("Merged fallback");
            foreach (var code in merged)
            {
                budget.Add(code, merged.Length);
            }
            snapshot = new PromoCodeSnapshot(merged, metadata.Note);
        }
        // Новым считается активный сейчас код, которого не было среди активных в предыдущем снимке.
        var appeared = snapshot.Codes.Where(code => code.IsActiveAt(now) &&
            (!previous.TryGetValue(code.Key, out var old) || !old.Code.IsActiveAt(now))).ToArray();
        var newKeys = appeared.Select(code => code.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var batchId = appeared.Length == 0 ? (long?)null : InsertBatch(transaction, pairId, now, appeared);

        using var delete = transaction.Command("DELETE FROM promo_codes WHERE pair_id = $pair;", ("$pair", pairId));
        var replacedRows = delete.ExecuteNonQuery();
        for (var index = 0; index < snapshot.Codes.Count; index++)
        {
            var code = snapshot.Codes[index];
            var appearanceId = newKeys.Contains(code.Key) ? batchId : previous.GetValueOrDefault(code.Key)?.AppearanceId;
            InsertCode(transaction, pairId, code, appearanceId, index);
        }

        var queued = batchId is { } id
            ? EnqueueBatch(transaction, pairId, id, now, appeared.Select(code => new DeliveryCode(code.Key, id)).ToArray())
            : 0;

        using var update = transaction.Command(
            "UPDATE pairs SET last_success_utc = $now, alternative_codes_note = $note WHERE id = $pair;",
            ("$now", now.UtcTicks), ("$note", snapshot.AlternativeCodesNote), ("$pair", pairId));
        update.ExecuteNonQuery();
        WriteCheck(transaction, pairId, cycle, attempt, now, "succeeded", retryAfter: retryAfter);
        PruneBatches(transaction, pairId);
        transaction.Commit();
        logger?.LogInformation(
            "SQLite saved the snapshot for {PairId} in promo_codes, cycle {CycleDate}, attempt {Attempt}. " +
            "Replaced {PreviousCount} rows with {CodeCount}; {NewActiveCount} newly available codes, batch {BatchId}, {QueuedCount} notifications queued.",
            pairId, cycle, attempt, replacedRows, snapshot.Codes.Count, appeared.Length, batchId, queued);
        if (batchId is not null)
        {
            SignalDeliveryChange();
        }

        return true;
    }

    public CatalogView GetCatalog(string pairId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var (lastSuccessfulAt, note) = ReadCatalogMetadata(transaction, pairId);
        var codes = ReadCurrentCodes(transaction, pairId);
        var now = timeProvider.GetUtcNow();
        return new CatalogView(lastSuccessfulAt, note,
            codes.Where(entry => entry.Code.IsActiveAt(now)).Select(entry => entry.Code).ToArray(),
            codes.Where(entry => entry.Code.Sections.HasFlag(PromoCodeSection.Livestream) && !entry.Code.IsActiveAt(now))
                .Select(entry => entry.Code).ToArray());
    }

    public BatchView? GetLatestBatch(string pairId) => GetNewCodes(pairId).Batch;

    public (DateTimeOffset? LastSuccessfulAt, BatchView? Batch) GetNewCodes(string pairId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var (lastSuccessfulAt, _) = ReadCatalogMetadata(transaction, pairId);
        using var command = transaction.Command(
            "SELECT id, detected_utc FROM batches WHERE pair_id = $pair ORDER BY id DESC LIMIT 1;", ("$pair", pairId));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return (lastSuccessfulAt, null);
        }

        var id = reader.GetInt64(0);
        var detectedAt = reader.ReadUtc(1);
        reader.Close();
        var now = timeProvider.GetUtcNow();
        var codes = ReadCurrentCodes(transaction, pairId)
            .Where(entry => entry.AppearanceId == id && entry.Code.IsActiveAt(now)).Select(entry => entry.Code).ToArray();
        return (lastSuccessfulAt, new BatchView(id, detectedAt, codes));
    }

    private static (DateTimeOffset? LastSuccessfulAt, string? Note) ReadCatalogMetadata(SqliteTransaction transaction, string pairId)
    {
        using var command = transaction.Command(
            "SELECT last_success_utc, alternative_codes_note FROM pairs WHERE id = $pair;", ("$pair", pairId));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            throw new ArgumentException($"Unknown pair '{pairId}'.", nameof(pairId));
        }

        return (reader.IsDBNull(0) ? null : reader.ReadUtc(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    private static List<CurrentCode> ReadCurrentCodes(SqliteTransaction transaction, string pairId)
    {
        using var command = transaction.Command(
            """
            SELECT code, code_key, region, rewards, sections, note, declared_expired, expires_utc,
                   expires_offset_minutes, appearance_batch_id, source_date_added
            FROM promo_codes WHERE pair_id = $pair ORDER BY position;
            """, ("$pair", pairId));
        using var reader = command.ExecuteReader();
        var codes = new List<CurrentCode>();
        while (reader.Read())
        {
            var expiry = reader.IsDBNull(7) ? (DateTimeOffset?)null :
                reader.ReadUtc(7).ToOffset(TimeSpan.FromMinutes(reader.GetInt32(8)));
            var rewards = JsonSerializer.Deserialize<PromoCodeReward[]>(reader.GetString(3), StoredJson)!;
            var code = new PromoCode(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                rewards, (PromoCodeSection)reader.GetInt32(4), reader.IsDBNull(5) ? null : reader.GetString(5),
                expiry, reader.GetBoolean(6))
            {
                SourceDateAdded = reader.IsDBNull(10) ? null : reader.GetString(10)
            };
            codes.Add(new CurrentCode(code, reader.IsDBNull(9) ? null : reader.GetInt64(9)));
        }

        return codes;
    }

    private static void InsertCode(SqliteTransaction transaction, string pairId, PromoCode code, long? appearanceId, int position)
    {
        using var command = transaction.Command(
            """
            INSERT INTO promo_codes (pair_id, code_key, code, region, rewards, sections, note, declared_expired,
                                     expires_utc, expires_offset_minutes, appearance_batch_id, position, source_date_added)
            VALUES ($pair, $key, $code, $region, $rewards, $sections, $note, $expired, $expiry, $offset, $batch, $position, $dateAdded);
            """, ("$pair", pairId), ("$key", code.Key), ("$code", code.Code), ("$region", code.Region),
            ("$rewards", JsonSerializer.Serialize(code.Rewards, StoredJson)), ("$sections", (int)code.Sections),
            ("$note", code.Note), ("$expired", code.DeclaredExpired), ("$expiry", code.ExpiresAt?.UtcTicks),
            ("$offset", code.ExpiresAt is { } expiry ? (int)expiry.Offset.TotalMinutes : null),
            ("$batch", appearanceId), ("$position", position), ("$dateAdded", code.SourceDateAdded));
        command.ExecuteNonQuery();
    }

    private static long InsertBatch(SqliteTransaction transaction, string pairId, DateTimeOffset now, PromoCode[] codes)
    {
        using var command = transaction.Command(
            """
            INSERT INTO batches (pair_id, detected_utc, code_keys) VALUES ($pair, $now, $keys) RETURNING id;
            """, ("$pair", pairId), ("$now", now.UtcTicks), ("$keys", JsonSerializer.Serialize(codes.Select(code => code.Key))));
        return (long)command.ExecuteScalar()!;
    }

    private static void PruneBatches(SqliteTransaction transaction, string pairId)
    {
        using var command = transaction.Command(
            """
            DELETE FROM delivery_queue
            WHERE pair_id = $pair AND state IN ('delivered', 'cancelled')
                AND batch_id IN (
                    SELECT b.id FROM batches b WHERE b.pair_id = $pair
                        AND b.id < (SELECT MAX(id) FROM batches WHERE pair_id = $pair)
                        AND NOT EXISTS (SELECT 1 FROM promo_codes c WHERE c.pair_id = $pair AND c.appearance_batch_id = b.id)
                );
            DELETE FROM batches
            WHERE pair_id = $pair
                AND id < (SELECT MAX(id) FROM batches WHERE pair_id = $pair)
                AND NOT EXISTS (SELECT 1 FROM promo_codes c WHERE c.pair_id = $pair AND c.appearance_batch_id = batches.id)
                AND NOT EXISTS (SELECT 1 FROM delivery_queue q WHERE q.pair_id = $pair AND q.batch_id = batches.id);
            """, ("$pair", pairId));
        command.ExecuteNonQuery();
    }

    private sealed record CurrentCode(PromoCode Code, long? AppearanceId);
}
