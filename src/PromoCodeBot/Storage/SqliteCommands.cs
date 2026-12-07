using Microsoft.Data.Sqlite;

namespace PromoCodeBot.Storage;

internal static class SqliteCommands
{
    public static SqliteCommand Command(this SqliteTransaction transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    public static DateTimeOffset ReadUtc(this SqliteDataReader reader, int index) =>
        new(reader.GetInt64(index), TimeSpan.Zero);
}
