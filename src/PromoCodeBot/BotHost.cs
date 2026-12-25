using System.Globalization;
using System.Net;
using Microsoft.Extensions.Logging.Console;
using PromoCodeBot.Catalog;
using PromoCodeBot.Game8;
using PromoCodeBot.Scheduling;
using PromoCodeBot.Storage;
using PromoCodeBot.Telegram;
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

        builder.Services.AddSingleton(TimeProvider.System);
        builder.Logging.AddConsole(options => options.FormatterName = BotConsoleFormatter.FormatterName)
            .AddConsoleFormatter<BotConsoleFormatter, ConsoleFormatterOptions>();
        builder.Services.AddSingleton(timeZone);
        builder.Services.AddSingleton(services => DailyCheckSchedule.WithJitter(
            checkTime, timeZone, services.GetRequiredService<SqliteDatabase>().ReadScheduleSeed()));
        builder.Services.AddSingleton(PromoGame.ZenlessZoneZero);
        builder.Services.AddSingleton(PromoGame.PetitPlanet);
        builder.Services.AddSingleton(PromoGame.GenshinImpact);
        builder.Services.AddSingleton(PromoGame.HonkaiStarRail);
        builder.Services.AddSingleton(new SqliteDatabase(config["Storage:DatabasePath"] ?? SqliteDatabase.DefaultPath, databaseKey));
        builder.Services.AddSingleton<PromoCodeStore>();
        builder.Services.AddSingleton<HourlyNotificationQueue>();

        builder.Services.AddHttpClient<Game8PageClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("PromoCodeBot/1.0");
            client.DefaultRequestHeaders.Accept.ParseAdd("text/html");
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = true,
            CookieContainer = new CookieContainer(),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli | DecompressionMethods.Deflate
        });
        builder.Services.AddSingleton<Game8PageParser>();
        builder.Services.AddSingleton<IPromoCodeSource, Game8Source>();
        foreach (var site in new[] { "prydwen", "petithub" })
        {
            builder.Services.AddSingleton<IPromoCodeSource>(services =>
                new CardSource(services.GetRequiredService<Game8PageClient>(), site));
        }
        builder.Services.AddSingleton<ScheduledPromoCodeCheck>();
        builder.Services.AddHostedService<Worker>();

        var tokenFile = config["Telegram:TokenFile"];
        var token = config["Telegram:Token"] ?? config["TELEGRAM_BOT_TOKEN"];
        if (!string.IsNullOrWhiteSpace(tokenFile))
        {
            token = File.ReadAllText(tokenFile).Trim();
            if (token.Length == 0)
            {
                throw new InvalidOperationException("The file configured by Telegram__TokenFile is empty.");
            }
        }

        if (!string.IsNullOrWhiteSpace(token))
        {
            builder.Services.AddHttpClient("Telegram", client => client.Timeout = TimeSpan.FromSeconds(110)).RemoveAllLoggers();
            builder.Services.AddSingleton<ITelegramBotClient>(services => new TelegramApiClient(token.Trim(),
                services.GetRequiredService<IHttpClientFactory>().CreateClient("Telegram")));
            builder.Services.AddSingleton<TelegramMessages>();
            builder.Services.AddSingleton<TelegramUpdateHandler>();
            builder.Services.AddHostedService<TelegramWorker>();
            builder.Services.AddHostedService<TelegramDeliveryWorker>();
        }

        if (config.GetValue<bool>("Health:Enabled"))
        {
            builder.Services.AddHostedService<BotHealthWorker>();
        }

        return builder;
    }

    internal static void Initialize(IHost host)
    {
        host.Services.GetRequiredService<SqliteDatabase>().Initialize(
            host.Services.GetRequiredService<TimeZoneInfo>(), host.Services.GetServices<PromoGame>().ToArray());
    }
}
