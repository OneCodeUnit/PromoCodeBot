using PromoCodeBot;
using PromoCodeBot.Catalog;
using PromoCodeBot.Game8;
using PromoCodeBot.Storage;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(PromoCodePair.ZenlessZoneZeroGame8);
builder.Services.AddSingleton(new SqliteDatabase(builder.Configuration["Storage:DatabasePath"] ?? SqliteDatabase.DefaultPath));
builder.Services.AddSingleton<PromoCodeStore>();
builder.Services.AddHttpClient<Game8PageClient>(client => client.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton<Game8PageParser>();
builder.Services.AddHostedService<Worker>();

using var host = builder.Build();
host.Services.GetRequiredService<SqliteDatabase>().Initialize(host.Services.GetRequiredService<PromoCodePair>().Id);
await host.RunAsync();
