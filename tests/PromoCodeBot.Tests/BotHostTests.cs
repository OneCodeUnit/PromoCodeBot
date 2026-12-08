using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PromoCodeBot.Storage;

namespace PromoCodeBot.Tests;

public sealed class BotHostTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("promocodebot-host-").FullName;

    [Theory]
    [InlineData(false, "Set Storage__DatabaseKeyFile")]
    [InlineData(true, "must contain a database encryption key")]
    public void StartupRejectsAMissingOrEmptyDatabaseKey(bool emptyFile, string diagnostic)
    {
        var keyFile = emptyFile ? Path.Combine(directory, "database-key") : "";
        if (emptyFile)
        {
            File.WriteAllText(keyFile, "  \r\n");
        }

        var error = Assert.Throws<InvalidOperationException>(() => BotHost.CreateBuilder(
            ["--Schedule:CheckTime=09:00", "--Schedule:TimeZone=Europe/Moscow", $"--Storage:DatabaseKeyFile={keyFile}"]));

        Assert.Contains(diagnostic, error.Message);
        Assert.Equal(emptyFile ? 1 : 0, Directory.GetFiles(directory).Length);
    }

    [Fact]
    public void StartupWithoutATelegramTokenInitializesStorageAndWritesConfiguredLogs()
    {
        const string key = "test-host-file-key";
        var keyFile = Path.Combine(directory, "database-key");
        var databasePath = Path.Combine(directory, "bot.sqlite");
        var logPath = Path.Combine(directory, "worker.log");
        File.WriteAllText(keyFile, key + "\r\n");
        var builder = BotHost.CreateBuilder(
        [
            "--Schedule:CheckTime=09:00", "--Schedule:TimeZone=Europe/Moscow", "--Telegram:Token=",
            $"--Storage:DatabaseKeyFile={keyFile}", $"--Storage:DatabasePath={databasePath}", $"--Logging:FilePath={logPath}"
        ]);
        using (var host = builder.Build())
        {
            using var initializedConnection = host.Services.GetRequiredService<SqliteDatabase>().CreateConnection();
            try
            {
                BotHost.Initialize(host);
                Assert.IsType<Worker>(Assert.Single(host.Services.GetServices<IHostedService>()));
                host.Services.GetRequiredService<ILogger<BotHostTests>>().LogInformation("Test host initialized.");
            }
            finally
            {
                SqliteConnection.ClearPool(initializedConnection);
            }
        }

        var database = new SqliteDatabase(databasePath, key);
        using var connection = database.CreateConnection();
        try
        {
            Assert.Equal(32, database.ReadScheduleSeed().Length);
        }
        finally
        {
            SqliteConnection.ClearPool(connection);
        }

        var log = File.ReadAllText(Assert.Single(Directory.GetFiles(directory, "worker*.log")));
        Assert.Contains("Test host initialized.", log);
        Assert.DoesNotContain(key, log);
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            File.Delete(file);
        }

        Directory.Delete(directory);
    }
}
