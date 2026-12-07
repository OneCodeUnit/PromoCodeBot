using Microsoft.Data.Sqlite;

namespace PromoCodeBot.Storage;

public sealed class SqliteDatabase(string databasePath)
{
    public const string DefaultPath = "/app/data/promocodebot.db";

    private readonly string path = Path.GetFullPath(databasePath);

    public void Initialize(params string[] pairIds)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var connection = Open();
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
            using var migration = transaction.Command(Migrations[index]);
            migration.ExecuteNonQuery();
            using var setVersion = transaction.Command($"PRAGMA user_version = {index + 1};");
            setVersion.ExecuteNonQuery();
        }

        foreach (var pairId in pairIds)
        {
            using var register = transaction.Command(
                "INSERT INTO pairs (id) VALUES ($pair) ON CONFLICT (id) DO NOTHING;", ("$pair", pairId));
            register.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    internal SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            ForeignKeys = true
        }.ToString());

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

    private static readonly string[] Migrations =
    [
        """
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
        """
    ];
}
