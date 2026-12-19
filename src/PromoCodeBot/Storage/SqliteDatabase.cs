using Microsoft.Data.Sqlite;
using PromoCodeBot.Catalog;
using PromoCodeBot.Scheduling;

namespace PromoCodeBot.Storage;

public sealed class SqliteDatabase
{
    public const string DefaultPath = "/app/data/promocodebot.db";

    private readonly string path;
    private readonly string connectionString;

    /// <summary>Создаёт настройки подключения к зашифрованной базе SQLite3 Multiple Ciphers.</summary>
    public SqliteDatabase(string databasePath, string databaseKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseKey);
        path = Path.GetFullPath(databasePath);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            ForeignKeys = true,
            Password = databaseKey
        }.ToString();
    }

    /// <summary>Проверяет шифр, затем применяет миграции и регистрирует источники в одной транзакции.</summary>
    public void Initialize(TimeZoneInfo timeZone, params PromoCodePair[] pairs)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var connection = Open();
        using (var cipher = connection.CreateCommand())
        {
            cipher.CommandText = "SELECT sqlite3mc_config('default:cipher');";
            if (cipher.ExecuteScalar() is not "chacha20")
            {
                throw new InvalidOperationException("The PromoCodeBot database requires SQLite3 Multiple Ciphers with ChaCha20-Poly1305.");
            }
        }

        using (var wal = connection.CreateCommand())
        {
            wal.CommandText = "PRAGMA journal_mode = WAL;";
            wal.ExecuteScalar();
        }

        using var transaction = connection.BeginTransaction(deferred: false);
        using var readVersion = transaction.Command("PRAGMA user_version;");
        var version = (long)readVersion.ExecuteScalar()!;
        if (version < 0 || version > Migrations.Length)
        {
            throw new InvalidDataException($"Unsupported PromoCodeBot database version {version}.");
        }

        for (var index = (int)version; index < Migrations.Length; index++)
        {
            Migrations[index](transaction, timeZone);

            using var setVersion = transaction.Command($"PRAGMA user_version = {index + 1};");
            setVersion.ExecuteNonQuery();
        }

        foreach (var pair in pairs)
        {
            ValidateSourceId(pair.SourceId);
            using var register = transaction.Command(
                """
                INSERT INTO pairs (id, source_id) VALUES ($pair, $source)
                ON CONFLICT (id) DO UPDATE SET source_id = excluded.source_id WHERE pairs.source_id = excluded.source_id;
                """, ("$pair", pair.Id), ("$source", pair.SourceId));
            if (register.ExecuteNonQuery() != 1)
            {
                throw new InvalidDataException($"Pair '{pair.Id}' is already registered for another source.");
            }
        }

        transaction.Commit();
    }

    public byte[] ReadScheduleSeed()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT jitter_seed FROM schedule_settings WHERE id = 1;";
        return (byte[])command.ExecuteScalar()!;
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

    internal SqliteConnection Open()
    {
        var connection = CreateConnection();

        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal SqliteConnection CreateConnection() => new(connectionString);

    private static void ValidateSourceId(string sourceId)
    {
        if (sourceId.Length == 0 || sourceId.Any(character =>
            !char.IsAsciiLetterLower(character) && !char.IsAsciiDigit(character) && character != '_'))
        {
            throw new InvalidDataException($"Invalid source identifier '{sourceId}'.");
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

    private static void AddGame8DateAdded(SqliteTransaction transaction, TimeZoneInfo _)
    {
        foreach (var table in ReadLegacyCodeTables(transaction))
        {
            using var alter = transaction.Command($"ALTER TABLE {table} ADD COLUMN game8_date_added TEXT;");
            alter.ExecuteNonQuery();
        }
    }

    private static void MigratePromoCodes(SqliteTransaction transaction, TimeZoneInfo _)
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
        string sql, Action<SqliteTransaction, TimeZoneInfo>? after = null) =>
        (transaction, timeZone) =>
        {
            using var migration = transaction.Command(sql);
            migration.ExecuteNonQuery();
            after?.Invoke(transaction, timeZone);
        };

    private static readonly Action<SqliteTransaction, TimeZoneInfo>[] Migrations =
    [
        SqlMigration("""
        CREATE TABLE pairs (
            id TEXT NOT NULL PRIMARY KEY,
            last_success_utc INTEGER,
            alternative_codes_note TEXT
        );

        CREATE TABLE subscriptions (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            chat_id INTEGER NOT NULL,
            pair_id TEXT NOT NULL REFERENCES pairs (id),
            format TEXT NOT NULL CHECK (format IN ('text', 'link')),
            UNIQUE (chat_id, pair_id),
            UNIQUE (pair_id, id)
        );

        CREATE TABLE batches (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            pair_id TEXT NOT NULL REFERENCES pairs (id),
            detected_utc INTEGER NOT NULL,
            code_keys TEXT NOT NULL CHECK (json_array_length(code_keys) > 0),
            UNIQUE (pair_id, id)
        );

        CREATE TABLE current_codes (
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
            CHECK ((expires_utc IS NULL) = (expires_offset_minutes IS NULL)),
            PRIMARY KEY (pair_id, code_key),
            FOREIGN KEY (pair_id, appearance_batch_id) REFERENCES batches (pair_id, id)
        );

        CREATE TABLE checks (
            pair_id TEXT NOT NULL REFERENCES pairs (id),
            cycle_date TEXT NOT NULL,
            attempt INTEGER NOT NULL CHECK (attempt BETWEEN 1 AND 6),
            next_attempt_utc INTEGER,
            finished_utc INTEGER NOT NULL,
            result TEXT NOT NULL CHECK (result IN ('retry', 'failed', 'succeeded')),
            diagnostic TEXT,
            CHECK ((result = 'retry') = (next_attempt_utc IS NOT NULL)),
            PRIMARY KEY (pair_id, cycle_date)
        );

        CREATE TABLE delivery_queue (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            pair_id TEXT NOT NULL,
            subscription_id INTEGER NOT NULL,
            kind TEXT NOT NULL CHECK (kind IN ('welcome', 'new')),
            batch_id INTEGER,
            part_number INTEGER NOT NULL CHECK (part_number >= 1),
            codes TEXT NOT NULL CHECK (json_array_length(codes) > 0),
            state TEXT NOT NULL CHECK (state IN ('pending', 'delivered', 'cancelled')),
            next_attempt_utc INTEGER NOT NULL,
            CHECK ((kind = 'new') = (batch_id IS NOT NULL)),
            FOREIGN KEY (pair_id, subscription_id) REFERENCES subscriptions (pair_id, id) ON DELETE CASCADE,
            FOREIGN KEY (pair_id, batch_id) REFERENCES batches (pair_id, id)
        );

        CREATE UNIQUE INDEX welcome_part ON delivery_queue (subscription_id, part_number) WHERE kind = 'welcome';
        CREATE UNIQUE INDEX batch_part ON delivery_queue (subscription_id, batch_id, part_number) WHERE kind = 'new';
        CREATE INDEX delivery_subscription ON delivery_queue (pair_id, subscription_id);
        CREATE INDEX delivery_due ON delivery_queue (state, next_attempt_utc, id);
        """),
        SqlMigration("""
        ALTER TABLE pairs ADD COLUMN source_id TEXT NOT NULL DEFAULT 'game8';
        CREATE UNIQUE INDEX pair_source ON pairs (id, source_id);

        CREATE TABLE notification_preferences (
            chat_id INTEGER PRIMARY KEY,
            local_time_ticks INTEGER NOT NULL CHECK (local_time_ticks BETWEEN 0 AND 863999999999)
        );

        ALTER TABLE delivery_queue ADD COLUMN available_utc INTEGER NOT NULL DEFAULT 0;
        UPDATE delivery_queue SET available_utc = next_attempt_utc;
        CREATE TABLE IF NOT EXISTS codes_game8 (
            pair_id TEXT NOT NULL,
            source_id TEXT NOT NULL DEFAULT 'game8' CHECK (source_id = 'game8'),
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
            CHECK ((expires_utc IS NULL) = (expires_offset_minutes IS NULL)),
            PRIMARY KEY (pair_id, code_key),
            FOREIGN KEY (pair_id, source_id) REFERENCES pairs (id, source_id),
            FOREIGN KEY (pair_id, appearance_batch_id) REFERENCES batches (pair_id, id)
        );

        INSERT INTO codes_game8 (pair_id, code_key, code, region, rewards, sections, note, declared_expired,
                                 expires_utc, expires_offset_minutes, appearance_batch_id, position)
        SELECT pair_id, code_key, code, region, rewards, sections, note, declared_expired,
               expires_utc, expires_offset_minutes, appearance_batch_id, position
        FROM current_codes;
        DROP TABLE current_codes;
        """),
        SqlMigration("""
        CREATE TABLE notification_hours (
            chat_id INTEGER PRIMARY KEY,
            local_hour INTEGER NOT NULL CHECK (local_hour BETWEEN 0 AND 23)
        );
        INSERT INTO notification_hours (chat_id, local_hour)
        SELECT chat_id, ((local_time_ticks + 35999999999) / 36000000000) % 24 FROM notification_preferences;
        DROP TABLE notification_preferences;

        ALTER TABLE delivery_queue ADD COLUMN hourly INTEGER NOT NULL DEFAULT 0 CHECK (hourly IN (0, 1));
        ALTER TABLE delivery_queue ADD COLUMN retry_after_utc INTEGER;
        UPDATE delivery_queue
        SET hourly = kind = 'new' AND subscription_id IN (
                SELECT s.id FROM subscriptions s JOIN notification_hours h ON h.chat_id = s.chat_id),
            retry_after_utc = CASE WHEN next_attempt_utc > available_utc THEN next_attempt_utc ELSE NULL END;
        DROP INDEX delivery_due;
        ALTER TABLE delivery_queue DROP COLUMN next_attempt_utc;

        CREATE INDEX delivery_hourly_due ON delivery_queue (available_utc, id)
            WHERE state = 'pending' AND hourly = 1 AND retry_after_utc IS NULL;
        CREATE INDEX delivery_immediate_due ON delivery_queue (COALESCE(retry_after_utc, available_utc), id)
            WHERE state = 'pending' AND (hourly = 0 OR retry_after_utc IS NOT NULL);
        """, RoundLegacyDeliveryTimes),
        SqlMigration("""
        CREATE TABLE schedule_settings (
            id INTEGER PRIMARY KEY CHECK (id = 1),
            jitter_seed BLOB NOT NULL CHECK (length(jitter_seed) = 32)
        );
        INSERT INTO schedule_settings (id, jitter_seed) VALUES (1, randomblob(32));
        """),
        SqlMigration("""
        CREATE TABLE delivery_chat_state (
            chat_id INTEGER PRIMARY KEY,
            blocked INTEGER NOT NULL DEFAULT 0 CHECK (blocked IN (0, 1)),
            next_send_utc INTEGER NOT NULL
        );

        CREATE TABLE delivery_plans (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            subscription_id INTEGER NOT NULL REFERENCES subscriptions (id) ON DELETE CASCADE,
            payload TEXT NOT NULL CHECK (json_valid(payload)),
            next_part INTEGER NOT NULL DEFAULT 0 CHECK (next_part >= 0),
            failures INTEGER NOT NULL DEFAULT 0 CHECK (failures >= 0),
            next_attempt_utc INTEGER NOT NULL
        );
        CREATE INDEX delivery_plan_due ON delivery_plans (next_attempt_utc, id);
        CREATE INDEX delivery_plan_subscription ON delivery_plans (subscription_id);

        CREATE TABLE delivery_plan_jobs (
            job_id INTEGER PRIMARY KEY REFERENCES delivery_queue (id) ON DELETE CASCADE,
            plan_id INTEGER NOT NULL REFERENCES delivery_plans (id) ON DELETE CASCADE
        );
        CREATE INDEX delivery_jobs_by_plan ON delivery_plan_jobs (plan_id);
        """),
        SqlMigration("""
        ALTER TABLE schedule_settings ADD COLUMN telegram_retry_after_utc INTEGER NOT NULL DEFAULT 0;
        """),
        AddGame8DateAdded,
        MigratePromoCodes,
        SqlMigration("""
        CREATE TABLE delivery_payloads (
            id INTEGER PRIMARY KEY,
            body TEXT NOT NULL UNIQUE CHECK (json_valid(body))
        );
        INSERT OR IGNORE INTO delivery_payloads(body) SELECT payload FROM delivery_plans;
        ALTER TABLE delivery_plans ADD COLUMN payload_id INTEGER REFERENCES delivery_payloads(id);
        UPDATE delivery_plans SET payload_id = (SELECT id FROM delivery_payloads WHERE body = delivery_plans.payload);
        ALTER TABLE delivery_plans DROP COLUMN payload;
        CREATE INDEX delivery_payload_refs ON delivery_plans(payload_id);
        CREATE TRIGGER release_delivery_payload AFTER DELETE ON delivery_plans BEGIN
            DELETE FROM delivery_payloads WHERE id = OLD.payload_id
                AND NOT EXISTS (SELECT 1 FROM delivery_plans WHERE payload_id = OLD.payload_id);
        END;
        """)
    ];
}
