using PromoCodeBot.Storage;

namespace PromoCodeBot;

internal sealed class BotHealthWorker(IServiceProvider services, SqliteDatabase database,
    TimeProvider clock, ILogger<BotHealthWorker> logger) : BackgroundService
{
    internal const string Heartbeat = "/tmp/promocodebot.heartbeat";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var workers = services.GetServices<IHostedService>().OfType<BackgroundService>()
            .Where(worker => worker != this).ToArray();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (workers.All(worker => worker.ExecuteTask is { IsCompleted: false }))
                {
                    _ = database.ReadScheduleSeed();
                    await File.WriteAllTextAsync(Heartbeat, "ok", stoppingToken);
                }
                else
                {
                    logger.LogWarning("A background worker is not running.");
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                logger.LogWarning("Health probe failed ({ErrorType}).", error.GetType().Name);
            }

            await Task.Delay(TimeSpan.FromSeconds(30), clock, stoppingToken);
        }
    }
}
