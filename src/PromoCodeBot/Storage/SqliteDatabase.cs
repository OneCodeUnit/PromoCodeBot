using Microsoft.Data.Sqlite;
using PromoCodeBot.Catalog;

namespace PromoCodeBot.Storage;

public sealed partial class SqliteDatabase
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
    public void Initialize(TimeZoneInfo timeZone, params PromoGame[] games)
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

        foreach (var pair in games)
        {
            using var register = transaction.Command("INSERT INTO games (id) VALUES ($id) ON CONFLICT DO NOTHING;",
                ("$id", pair.Id));
            register.ExecuteNonQuery();
        }

        if (version < 13)
        {
            using var unknown = transaction.Command("""
                SELECT id FROM games WHERE id NOT IN (SELECT value FROM json_each($ids)) LIMIT 1;
                """, ("$ids", System.Text.Json.JsonSerializer.Serialize(games.Select(game => game.Id))));
            if (unknown.ExecuteScalar() is string id)
            {
                throw new InvalidDataException($"No game mapping for legacy catalog '{id}'.");
            }
            UpgradePlans(transaction, games);
        }
        SqlMigration("Game8Archive")(transaction, timeZone);
        transaction.Commit();
    }

    public byte[] ReadScheduleSeed()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT jitter_seed FROM schedule_settings WHERE id = 1;";
        return (byte[])command.ExecuteScalar()!;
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
}
