using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using PromoCodeBot.Game8;
using PromoCodeBot.Storage;

namespace PromoCodeBot.Tests;

public sealed class BotHostTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("promocodebot-host-").FullName;

    [Fact]
    public async Task Game8RequestsHtmlReusesCookiesAndDecodesCompressedResponses()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var keyFile = Path.Combine(directory, "database-key");
        File.WriteAllText(keyFile, "test-key");
        var builder = BotHost.CreateBuilder([$"--Storage:DatabaseKeyFile={keyFile}"]);
        using var host = builder.Build();
        var factory = host.Services.GetRequiredService<IHttpClientFactory>();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = $"http://{listener.LocalEndpoint}/article";

        foreach (var encoding in new[] { "gzip", "br", "deflate" })
        {
            using var client = factory.CreateClient(nameof(Game8PageClient));
            var download = client.GetStringAsync(url, token);
            using var connection = await listener.AcceptTcpClientAsync(token);
            using var stream = connection.GetStream();
            using var reader = new StreamReader(stream);
            var lines = new List<string>();
            while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
            {
                lines.Add(line);
            }
            Assert.Contains("Accept: text/html", lines);
            Assert.Contains("User-Agent: PromoCodeBot/1.0", lines);
            Assert.Contains(lines, line => line.StartsWith("Accept-Encoding:") && line.Contains(encoding));
            if (encoding != "gzip")
            {
                Assert.Contains("Cookie: session=test", lines);
            }

            using var body = new MemoryStream();
            using (Stream compressor = encoding switch
            {
                "gzip" => new GZipStream(body, CompressionLevel.Fastest, true),
                "br" => new BrotliStream(body, CompressionLevel.Fastest, true),
                _ => new ZLibStream(body, CompressionLevel.Fastest, true)
            })
            {
                compressor.Write("<html>codes</html>"u8);
            }
            var headers = "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: text/html\r\n" +
                $"Content-Encoding: {encoding}\r\nContent-Length: {body.Length}\r\nSet-Cookie: session=test; Path=/\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), token);
            await stream.WriteAsync(body.ToArray(), token);
            Assert.Equal("<html>codes</html>", await download);
        }
    }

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
