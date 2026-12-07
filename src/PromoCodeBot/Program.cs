using PromoCodeBot;
using PromoCodeBot.Catalog;
using PromoCodeBot.Game8;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(PromoCodePair.ZenlessZoneZeroGame8);
builder.Services.AddHttpClient<Game8PageClient>(client => client.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton<Game8PageParser>();
builder.Services.AddHostedService<Worker>();

using var host = builder.Build();
await host.RunAsync();
