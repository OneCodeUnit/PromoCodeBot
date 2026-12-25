using System.Text.Json;
using Microsoft.Data.Sqlite;
using PromoCodeBot.Catalog;

namespace PromoCodeBot.Storage;

public sealed record CatalogView(
    DateTimeOffset? LastSuccessfulAt,
    string? AlternativeCodesNote,
    IReadOnlyList<PromoCode> ActiveCodes);

public sealed record BatchView(long Id, DateTimeOffset DetectedAt, IReadOnlyList<PromoCode> ActiveCodes);

public sealed partial class PromoCodeStore
{
    private static readonly JsonSerializerOptions StoredJson = new() { IgnoreReadOnlyProperties = true };

    /// <summary>Атомарно обновляет каталог и историю кодов и ставит уведомления в очередь.</summary>
    /// <returns><see langword="false"/>, если уже записана более новая попытка и снимок устарел.</returns>
    public bool ApplySnapshot(string gameId, DateOnly cycle, int attempt, PromoCodeSnapshot snapshot,
        bool isFallback = false, DateTimeOffset? retryAfter = null)
    {
        ValidateAttempt(attempt);
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (!CanRecordAttempt(ReadLatestCheck(transaction, gameId), cycle, attempt))
        {
            logger?.LogInformation("SQLite ignored an obsolete snapshot for {GameId}, cycle {CycleDate}, attempt {Attempt}.",
                gameId, cycle, attempt);
            return false;
        }

        var now = timeProvider.GetUtcNow();
        var metadata = ReadCatalogMetadata(transaction, gameId);
        var expired = ArchiveCodes(transaction, gameId, snapshot, now, isFallback);
        var previous = ReadCurrentCodes(transaction, gameId, now)
            .ToDictionary(entry => entry.Code.Key, StringComparer.OrdinalIgnoreCase);
        var codes = snapshot.Codes.Where(code => !expired.Contains(code.Key)).ToArray();
        if (isFallback)
        {
            // Резервный список может быть неполным. Отсутствие кода в нём не означает отзыв.
            var fallback = codes.ToDictionary(code => code.Key, StringComparer.OrdinalIgnoreCase);
            codes = [.. codes.Where(code => !previous.ContainsKey(code.Key)),
                .. previous.Values.Select(entry => MergeFallback(entry.Code, fallback.GetValueOrDefault(entry.Code.Key), now))];
            var budget = new CatalogBudget("Merged fallback");
            var count = 0;
            foreach (var code in codes.Where(code => code.IsActiveAt(now)))
            {
                budget.Add(code, ++count);
            }
        }
        var appeared = codes.Where(code => code.IsActiveAt(now) && !previous.ContainsKey(code.Key)).ToArray();
        var batchId = appeared.Length == 0 ? (long?)null : InsertBatch(transaction, gameId, now, appeared);

        for (var index = 0; index < codes.Length; index++)
        {
            var code = codes[index];
            var old = previous.GetValueOrDefault(code.Key);
            var active = code.IsActiveAt(now);
            var appearanceId = active ? old?.AppearanceId ?? batchId : null;
            UpsertCode(transaction, gameId, code with
            {
                DeclaredExpired = !active,
                ExpiresAt = code.ExpiresAt ?? old?.Code.ExpiresAt
            }, appearanceId, index);
        }

        var queued = batchId is { } id
            ? EnqueueBatch(transaction, gameId, id, now, appeared.Select(code => new DeliveryCode(code.Key, id)).ToArray())
            : 0;

        using var update = transaction.Command(
            "UPDATE games SET last_success_utc = $now, alternative_codes_note = $note WHERE id = $pair;",
            ("$now", now.UtcTicks), ("$note", isFallback ? metadata.Note : snapshot.AlternativeCodesNote), ("$pair", gameId));
        update.ExecuteNonQuery();
        WriteCheck(transaction, gameId, cycle, attempt, now, "succeeded", retryAfter: retryAfter);
        PruneBatches(transaction, gameId);
        transaction.Commit();
        logger?.LogInformation(
            "SQLite saved the snapshot for {GameId} in promo_codes, cycle {CycleDate}, attempt {Attempt}. " +
            "{NewActiveCount} new codes, batch {BatchId}, {QueuedCount} notifications queued.",
            gameId, cycle, attempt, appeared.Length, batchId, queued);
        if (batchId is not null)
        {
            SignalDeliveryChange();
        }

        return true;
    }

    public CatalogView GetCatalog(string gameId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var (lastSuccessfulAt, note) = ReadCatalogMetadata(transaction, gameId);
        var codes = ReadCurrentCodes(transaction, gameId, timeProvider.GetUtcNow());
        return new CatalogView(lastSuccessfulAt, note, codes.Select(entry => entry.Code).ToArray());
    }

    public BatchView? GetLatestBatch(string gameId) => GetNewCodes(gameId).Batch;

    public (DateTimeOffset? LastSuccessfulAt, BatchView? Batch) GetNewCodes(string gameId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var (lastSuccessfulAt, _) = ReadCatalogMetadata(transaction, gameId);
        using var command = transaction.Command(
            "SELECT id, detected_utc FROM batches WHERE game_id = $pair ORDER BY id DESC LIMIT 1;", ("$pair", gameId));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return (lastSuccessfulAt, null);
        }

        var id = reader.GetInt64(0);
        var detectedAt = reader.ReadUtc(1);
        reader.Close();
        var codes = ReadCurrentCodes(transaction, gameId, timeProvider.GetUtcNow())
            .Where(entry => entry.AppearanceId == id).Select(entry => entry.Code).ToArray();
        return (lastSuccessfulAt, new BatchView(id, detectedAt, codes));
    }

    private static (DateTimeOffset? LastSuccessfulAt, string? Note) ReadCatalogMetadata(SqliteTransaction transaction, string gameId)
    {
        using var command = transaction.Command(
            "SELECT last_success_utc, alternative_codes_note FROM games WHERE id = $pair;", ("$pair", gameId));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            throw new ArgumentException($"Unknown pair '{gameId}'.", nameof(gameId));
        }

        return (reader.IsDBNull(0) ? null : reader.ReadUtc(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    private static PromoCode MergeFallback(PromoCode current, PromoCode? fallback, DateTimeOffset now)
    {
        if (fallback is null)
        {
            return current;
        }

        return current with
        {
            DeclaredExpired = !fallback.IsActiveAt(now),
            ExpiresAt = current.ExpiresAt ?? fallback.ExpiresAt
        };
    }

    private static HashSet<string> ArchiveCodes(SqliteTransaction transaction, string gameId,
        PromoCodeSnapshot snapshot, DateTimeOffset now, bool isFallback)
    {
        var keys = JsonSerializer.Serialize(snapshot.Codes.Select(code => code.Key));
        // Отвязываем историю от подборок, чтобы не удерживать завершённые рассылки.
        using var expire = transaction.Command(
            """
            UPDATE promo_codes SET declared_expired = 1, appearance_batch_id = NULL
            WHERE game_id = $pair AND declared_expired = 0
                AND (expires_utc <= $now OR ($full AND code_key NOT IN (SELECT value FROM json_each($keys))));
            """, ("$pair", gameId), ("$now", now.UtcTicks), ("$full", !isFallback), ("$keys", keys));
        expire.ExecuteNonQuery();

        if (snapshot.ArchivedKeys.Count > 0)
        {
            using var archive = transaction.Command(
                """
                INSERT INTO promo_codes (game_id, code_key, code, rewards, sections, declared_expired, position)
                SELECT $pair, value, value, '[]', 1, 1, 0 FROM json_each($archive) WHERE true
                ON CONFLICT (game_id, code_key) DO UPDATE SET declared_expired = 1, appearance_batch_id = NULL
                WHERE declared_expired = 0;
                """, ("$pair", gameId), ("$archive", JsonSerializer.Serialize(snapshot.ArchivedKeys)));
            archive.ExecuteNonQuery();
        }

        using var select = transaction.Command(
            """
            SELECT code_key FROM promo_codes WHERE game_id = $pair AND declared_expired = 1
                AND code_key IN (SELECT value FROM json_each($keys));
            """, ("$pair", gameId), ("$keys", keys));
        using var reader = select.ExecuteReader();
        var expired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            expired.Add(reader.GetString(0));
        }
        return expired;
    }

    private static List<CurrentCode> ReadCurrentCodes(SqliteTransaction transaction, string gameId, DateTimeOffset now)
    {
        using var command = transaction.Command(
            """
            SELECT code, code_key, region, rewards, sections, note, declared_expired, expires_utc,
                   expires_offset_minutes, appearance_batch_id, source_date_added, sources
            FROM promo_codes WHERE game_id = $pair AND declared_expired = 0
                AND (expires_utc IS NULL OR expires_utc > $now) ORDER BY position;
            """, ("$pair", gameId), ("$now", now.UtcTicks));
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
                SourceDateAdded = reader.IsDBNull(10) ? null : reader.GetString(10),
                Sources = JsonSerializer.Deserialize<string[]>(reader.GetString(11))!
            };
            codes.Add(new CurrentCode(code, reader.IsDBNull(9) ? null : reader.GetInt64(9)));
        }

        return codes;
    }

    private static void UpsertCode(SqliteTransaction transaction, string gameId, PromoCode code, long? appearanceId, int position)
    {
        using var command = transaction.Command(
            """
            INSERT INTO promo_codes (game_id, code_key, code, region, rewards, sections, note, declared_expired,
                                     expires_utc, expires_offset_minutes, appearance_batch_id, position, source_date_added, sources)
            VALUES ($pair, $key, $code, $region, $rewards, $sections, $note, $expired, $expiry, $offset, $batch, $position, $dateAdded, $sources)
            ON CONFLICT (game_id, code_key) DO UPDATE SET
                code = excluded.code, region = excluded.region, rewards = excluded.rewards, sections = excluded.sections,
                note = excluded.note, declared_expired = excluded.declared_expired, expires_utc = excluded.expires_utc,
                expires_offset_minutes = excluded.expires_offset_minutes, appearance_batch_id = excluded.appearance_batch_id,
                position = excluded.position, source_date_added = excluded.source_date_added, sources = excluded.sources;
            """, ("$pair", gameId), ("$key", code.Key), ("$code", code.Code), ("$region", code.Region),
            ("$rewards", JsonSerializer.Serialize(code.Rewards, StoredJson)), ("$sections", (int)code.Sections),
            ("$note", code.Note), ("$expired", code.DeclaredExpired), ("$expiry", code.ExpiresAt?.UtcTicks),
            ("$offset", code.ExpiresAt is { } expiry ? (int)expiry.Offset.TotalMinutes : null),
            ("$batch", appearanceId), ("$position", position), ("$dateAdded", code.SourceDateAdded), ("$sources", JsonSerializer.Serialize(code.Sources)));
        command.ExecuteNonQuery();
    }

    private static long InsertBatch(SqliteTransaction transaction, string gameId, DateTimeOffset now, PromoCode[] codes)
    {
        using var command = transaction.Command(
            """
            INSERT INTO batches (game_id, detected_utc, code_keys) VALUES ($pair, $now, $keys) RETURNING id;
            """, ("$pair", gameId), ("$now", now.UtcTicks), ("$keys", JsonSerializer.Serialize(codes.Select(code => code.Key))));
        return (long)command.ExecuteScalar()!;
    }

    private static void PruneBatches(SqliteTransaction transaction, string gameId)
    {
        using var command = transaction.Command(
            """
            DELETE FROM delivery_queue
            WHERE game_id = $pair AND state IN ('delivered', 'cancelled')
                AND batch_id IN (
                    SELECT b.id FROM batches b WHERE b.game_id = $pair
                        AND b.id < (SELECT MAX(id) FROM batches WHERE game_id = $pair)
                        AND NOT EXISTS (SELECT 1 FROM promo_codes c WHERE c.game_id = $pair AND c.appearance_batch_id = b.id)
                );
            DELETE FROM batches
            WHERE game_id = $pair
                AND id < (SELECT MAX(id) FROM batches WHERE game_id = $pair)
                AND NOT EXISTS (SELECT 1 FROM promo_codes c WHERE c.game_id = $pair AND c.appearance_batch_id = batches.id)
                AND NOT EXISTS (SELECT 1 FROM delivery_queue q WHERE q.game_id = $pair AND q.batch_id = batches.id);
            """, ("$pair", gameId));
        command.ExecuteNonQuery();
    }

    private sealed record CurrentCode(PromoCode Code, long? AppearanceId);
}
