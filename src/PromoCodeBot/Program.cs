using System.Globalization;
using PromoCodeBot;
using PromoCodeBot.Catalog;
using PromoCodeBot.Game8;
using PromoCodeBot.Scheduling;
using PromoCodeBot.Storage;

var builder = Host.CreateApplicationBuilder(args);
var checkTime = TimeOnly.ParseExact(builder.Configuration["Schedule:CheckTime"] ?? "09:00", "HH:mm", CultureInfo.InvariantCulture);
var timeZone = TimeZoneInfo.FindSystemTimeZoneById(builder.Configuration["Schedule:TimeZone"] ?? "Europe/Moscow");

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(timeZone);
builder.Services.AddSingleton(services => DailyCheckSchedule.WithJitter(
    checkTime, timeZone, services.GetRequiredService<SqliteDatabase>().ReadScheduleSeed()));
builder.Services.AddSingleton(PromoCodePair.ZenlessZoneZeroGame8);
builder.Services.AddSingleton(new SqliteDatabase(builder.Configuration["Storage:DatabasePath"] ?? SqliteDatabase.DefaultPath));
builder.Services.AddSingleton<PromoCodeStore>();
builder.Services.AddSingleton<HourlyNotificationQueue>();
builder.Services.AddHttpClient<Game8PageClient>(client => client.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton<Game8PageParser>();
builder.Services.AddSingleton<ScheduledGame8Check>();
builder.Services.AddHostedService<Worker>();

using var host = builder.Build();
host.Services.GetRequiredService<SqliteDatabase>().Initialize(timeZone, host.Services.GetServices<PromoCodePair>().ToArray());
await host.RunAsync();
