using System.Text.Json;
using PromoCodeBot.Catalog;
using PromoCodeBot.Telegram;
using Microsoft.Data.Sqlite;
using PromoCodeBot.Scheduling;

namespace PromoCodeBot.Storage;

public sealed partial class SqliteDatabase
{
    private static void UpgradePlans(SqliteTransaction transaction, PromoGame[] games)
    {
        using var select = transaction.Command("""
            SELECT DISTINCT d.id, s.game_id FROM delivery_payloads d
            JOIN delivery_plans p ON p.payload_id = d.id JOIN subscriptions s ON s.id = p.subscription_id
            WHERE json_type(d.body, '$.Parts[0][0].Link') IS NOT NULL;
            """);
        using var reader = select.ExecuteReader();
        var rows = new List<(long Id, string Game)>();
        while (reader.Read()) rows.Add((reader.GetInt64(0), reader.GetString(1)));
        reader.Close();

        foreach (var (id, gameId) in rows)
        {
            var game = games.Single(g => g.Id == gameId);
            using var load = transaction.Command("SELECT body FROM delivery_payloads WHERE id = $id;", ("$id", id));
            var old = JsonSerializer.Deserialize<DeliveryDraft>((string)load.ExecuteScalar()!)!;
            var (draft, positions) = TelegramCards.UpgradeDraft(game, old);
            using var update = transaction.Command("""
                INSERT INTO delivery_payloads(body) VALUES ($body) ON CONFLICT(body) DO NOTHING;
                UPDATE delivery_plans SET payload_id = (SELECT id FROM delivery_payloads WHERE body = $body),
                    next_part = json_extract($positions, '$[' || next_part || ']')
                WHERE payload_id = $id AND subscription_id IN (SELECT id FROM subscriptions WHERE game_id = $game);
                DELETE FROM delivery_payloads WHERE id = $id AND NOT EXISTS
                    (SELECT 1 FROM delivery_plans WHERE payload_id = $id);
                """, ("$body", JsonSerializer.Serialize(draft)), ("$positions", JsonSerializer.Serialize(positions)),
                ("$game", gameId), ("$id", id));
            update.ExecuteNonQuery();
        }
    }

    private static void RoundLegacyDeliveryTimes(SqliteTransaction transaction, TimeZoneInfo timeZone)
    {
        // Старые почасовые задания приводятся к следующей границе часа в локальном часовом поясе.
        using var select = transaction.Command(
            "SELECT id, available_utc FROM delivery_queue WHERE state = 'pending' AND hourly = 1 AND retry_after_utc IS NULL;");
        using var reader = select.ExecuteReader();
        var changes = new List<(long Id, long Due)>();
        while (reader.Read())
        {
            var due = reader.ReadUtc(1);
            if (TimeZoneInfo.ConvertTime(due, timeZone).TimeOfDay.Ticks % TimeSpan.TicksPerHour != 0)
            {
                changes.Add((reader.GetInt64(0), DailyTime.NextHour(due, timeZone).UtcTicks));
            }
        }

        reader.Close();
        foreach (var (id, due) in changes)
        {
            using var update = transaction.Command("UPDATE delivery_queue SET available_utc = $due WHERE id = $id;",
                ("$due", due), ("$id", id));
            update.ExecuteNonQuery();
        }
    }

    private static List<string> ReadLegacyCodeTables(SqliteTransaction transaction)
    {
        // Версия 2 всегда создаёт codes_game8. Таблицы других источников появляются при их регистрации.
        using var select = transaction.Command("SELECT 'game8' UNION SELECT source_id FROM pairs;");
        using var reader = select.ExecuteReader();
        var tables = new List<string>();
        while (reader.Read())
        {
            // Имена таблиц формируются только из допустимых идентификаторов источников.
            var sourceId = reader.GetString(0);
            ValidateSourceId(sourceId);
            tables.Add($"codes_{sourceId}");
        }

        return tables;
    }

    private static void Migration007Game8DateAdded(SqliteTransaction transaction, TimeZoneInfo _)
    {
        foreach (var table in ReadLegacyCodeTables(transaction))
        {
            using var alter = transaction.Command($"ALTER TABLE {table} ADD COLUMN game8_date_added TEXT;");
            alter.ExecuteNonQuery();
        }
    }

    private static void Migration008PromoCodes(SqliteTransaction transaction, TimeZoneInfo _)
    {
        using var create = transaction.Command(
            """
            CREATE TABLE promo_codes (
                pair_id TEXT NOT NULL REFERENCES pairs (id),
                code_key TEXT COLLATE NOCASE NOT NULL,
                code TEXT NOT NULL,
                region TEXT,
                rewards TEXT NOT NULL CHECK (json_array_length(rewards) > 0),
                sections INTEGER NOT NULL CHECK (sections IN (1, 2, 3)),
                note TEXT,
                declared_expired INTEGER NOT NULL CHECK (declared_expired IN (0, 1)),
                expires_utc INTEGER,
                expires_offset_minutes INTEGER,
                appearance_batch_id INTEGER,
                position INTEGER NOT NULL CHECK (position >= 0),
                source_date_added TEXT,
                CHECK ((expires_utc IS NULL) = (expires_offset_minutes IS NULL)),
                PRIMARY KEY (pair_id, code_key),
                FOREIGN KEY (pair_id, appearance_batch_id) REFERENCES batches (pair_id, id)
            );
            """);
        create.ExecuteNonQuery();

        foreach (var table in ReadLegacyCodeTables(transaction))
        {
            using var migrate = transaction.Command(
                $"""
                INSERT INTO promo_codes (pair_id, code_key, code, region, rewards, sections, note, declared_expired,
                                         expires_utc, expires_offset_minutes, appearance_batch_id, position, source_date_added)
                SELECT pair_id, code_key, code, region, rewards, sections, note, declared_expired,
                       expires_utc, expires_offset_minutes, appearance_batch_id, position, game8_date_added
                FROM {table};
                DROP TABLE {table};
                """);
            migrate.ExecuteNonQuery();
        }

        using var dropIndex = transaction.Command("DROP INDEX pair_source;");
        dropIndex.ExecuteNonQuery();
    }

    private static Action<SqliteTransaction, TimeZoneInfo> SqlMigration(
        string name, Action<SqliteTransaction, TimeZoneInfo>? after = null) =>
        (transaction, timeZone) =>
        {
            using var stream = typeof(SqliteDatabase).Assembly.GetManifestResourceStream($"Migrations.{name}.sql")
                ?? throw new InvalidDataException($"Missing database migration {name}.");
            using var reader = new StreamReader(stream);
            using var migration = transaction.Command(reader.ReadToEnd());
            migration.ExecuteNonQuery();
            after?.Invoke(transaction, timeZone);
        };

    private static readonly Action<SqliteTransaction, TimeZoneInfo>[] Migrations =
    [
        SqlMigration("001_Initial"),
        SqlMigration("002_Sources"),
        SqlMigration("003_Hours", RoundLegacyDeliveryTimes),
        SqlMigration("004_Schedule"),
        SqlMigration("005_Delivery"),
        SqlMigration("006_Retry"),
        Migration007Game8DateAdded,
        Migration008PromoCodes,
        SqlMigration("009_SharedPayloads"),
        SqlMigration("010_CheckRetryAfter"),
        SqlMigration("011_FallbackRetryAfter"),
        SqlMigration("012_CodeHistory"),
        SqlMigration("013_Games")
    ];
}
