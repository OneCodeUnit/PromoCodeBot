using PromoCodeBot;

using var host = BotHost.CreateBuilder(args).Build();
BotHost.Initialize(host);
await host.RunAsync();
