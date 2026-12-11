using System.Globalization;
using PromoCodeBot.Catalog;
using PromoCodeBot.Game8;
using PromoCodeBot.Scheduling;
using PromoCodeBot.Storage;
using PromoCodeBot.Telegram;
using Serilog;
using Telegram.Bot;

namespace PromoCodeBot;

internal static class BotHost
{
    internal static HostApplicationBuilder CreateBuilder(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        var config = builder.Configuration;
        var checkTime = TimeOnly.ParseExact(config["Schedule:CheckTime"] ?? config["PROMOCODEBOT_CHECK_TIME"] ?? "09:00",
            "HH:mm", CultureInfo.InvariantCulture);
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(config["Schedule:TimeZone"] ?? config["PROMOCODEBOT_TIME_ZONE"] ?? "Europe/Moscow");
        var databaseKeyFile = config["Storage:DatabaseKeyFile"];
        if (string.IsNullOrWhiteSpace(databaseKeyFile))
        {
            throw new InvalidOperationException("Set Storage__DatabaseKeyFile to the file containing the database encryption key.");
        }

        var databaseKey = File.ReadAllText(databaseKeyFile).TrimEnd('\r', '\n');
        if (string.IsNullOrWhiteSpace(databaseKey))
        {
            throw new InvalidOperationException("The file configured by Storage__DatabaseKeyFile must contain a database encryption key.");
        }

        if (config["Logging:FilePath"] is { } logPath && !string.IsNullOrWhiteSpace(logPath))
        {
            builder.Logging.AddSerilog(new LoggerConfiguration()
                .MinimumLevel.Verbose()
                .WriteTo.File(logPath, rollingInterval: RollingInterval.Day, fileSizeLimitBytes: 10 * 1024 * 1024,
                    rollOnFileSizeLimit: true, retainedFileCountLimit: 14, retainedFileTimeLimit: TimeSpan.FromDays(14),
                    outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext} {Message:lj}{NewLine}{Exception}")
                .CreateLogger(), dispose: true);
        }

        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(timeZone);
        builder.Services.AddSingleton(services => DailyCheckSchedule.WithJitter(
            checkTime, timeZone, services.GetRequiredService<SqliteDatabase>().ReadScheduleSeed()));
        builder.Services.AddSingleton(PromoCodePair.ZenlessZoneZeroGame8);
        builder.Services.AddSingleton(PromoCodePair.PetitPlanetGame8);
        builder.Services.AddSingleton(PromoCodePair.GenshinImpactGame8);
        builder.Services.AddSingleton(PromoCodePair.HonkaiStarRailGame8);
        builder.Services.AddSingleton(new SqliteDatabase(config["Storage:DatabasePath"] ?? SqliteDatabase.DefaultPath, databaseKey));
        builder.Services.AddSingleton<PromoCodeStore>();
        builder.Services.AddSingleton<HourlyNotificationQueue>();
        builder.Services.AddHttpClient<Game8PageClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("PromoCodeBot/1.0");
        });
        builder.Services.AddSingleton<Game8PageParser>();
        builder.Services.AddSingleton<IPromoCodeSource, Game8Source>();
        builder.Services.AddSingleton<ScheduledPromoCodeCheck>();
        builder.Services.AddHostedService<Worker>();

        if ((config["Telegram:Token"] ?? config["TELEGRAM_BOT_TOKEN"]) is { } token && !string.IsNullOrWhiteSpace(token))
        {
            builder.Services.AddHttpClient("Telegram", client => client.Timeout = TimeSpan.FromSeconds(110)).RemoveAllLoggers();
            builder.Services.AddSingleton<ITelegramBotClient>(services => new TelegramBotClient(
                new TelegramBotClientOptions(token.Trim()) { RetryCount = 0 },
                services.GetRequiredService<IHttpClientFactory>().CreateClient("Telegram")));
            builder.Services.AddSingleton<TelegramMessages>();
            builder.Services.AddSingleton<TelegramUpdateHandler>();
            builder.Services.AddHostedService<TelegramWorker>();
            builder.Services.AddHostedService<TelegramDeliveryWorker>();
        }

        return builder;
    }

    internal static void Initialize(IHost host)
    {
        host.Services.GetRequiredService<SqliteDatabase>().Initialize(
            host.Services.GetRequiredService<TimeZoneInfo>(), host.Services.GetServices<PromoCodePair>().ToArray());
    }
}
