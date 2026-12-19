using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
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
    public void StartupWithoutATelegramTokenInitializesStorage()
    {
        const string key = "test-host-file-key";
        var keyFile = Path.Combine(directory, "database-key");
        var databasePath = Path.Combine(directory, "bot.sqlite");
        File.WriteAllText(keyFile, key + "\r\n");
        var builder = BotHost.CreateBuilder(
        [
            "--Schedule:CheckTime=09:00", "--Schedule:TimeZone=Europe/Moscow", "--Telegram:Token=",
            $"--Storage:DatabaseKeyFile={keyFile}", $"--Storage:DatabasePath={databasePath}"
        ]);
        using (var host = builder.Build())
        {
            using var initializedConnection = host.Services.GetRequiredService<SqliteDatabase>().CreateConnection();
            try
            {
                BotHost.Initialize(host);
                Assert.IsType<Worker>(Assert.Single(host.Services.GetServices<IHostedService>()));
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
    }

    [Theory]
    [InlineData(10, "19.12 13:14:59")]
    [InlineData(22, "20.12 01:14:59")]
    public void ConsoleUsesFixedUtcPlusThreeRegardlessOfSchedule(int utcHour, string expected)
    {
        var keyFile = Path.Combine(directory, "database-key");
        File.WriteAllText(keyFile, "test-key");
        var builder = BotHost.CreateBuilder(["--Schedule:TimeZone=UTC", $"--Storage:DatabaseKeyFile={keyFile}"]);
        builder.Services.AddSingleton<TimeProvider>(new TimerClock(new DateTimeOffset(2026, 12, 19, utcHour, 14, 59, TimeSpan.Zero)));
        using var host = builder.Build();
        var name = host.Services.GetRequiredService<IOptions<ConsoleLoggerOptions>>().Value.FormatterName;
        var formatter = Assert.Single(host.Services.GetServices<ConsoleFormatter>(), f => f.Name == name);
        var entry = new LogEntry<string>(LogLevel.Warning, "Test", 4, "Check", null, (message, _) => message);
        using var output = new StringWriter();
        formatter.Write(entry, null, output);
        Assert.Equal($"{expected} [Warning] Test[4] Check{Environment.NewLine}", output.ToString());
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            File.Delete(file);
        }

        Directory.Delete(directory);
    }

    [Fact]
    public void EmptyTelegramFileDoesNotFallBackToEnvironment()
    {
        var file = Path.Combine(directory, "empty-token");
        File.WriteAllText(file, " ");
        var key = Path.Combine(directory, "key");
        File.WriteAllText(key, "test-key");
        var error = Assert.Throws<InvalidOperationException>(() => BotHost.CreateBuilder(
            [$"--Storage:DatabaseKeyFile={key}", $"--Telegram:TokenFile={file}", "--Telegram:Token=unused"]));
        Assert.Contains("Telegram__TokenFile", error.Message);
    }
}
