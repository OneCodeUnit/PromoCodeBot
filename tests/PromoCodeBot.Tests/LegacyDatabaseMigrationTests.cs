using Microsoft.Data.Sqlite;
using PromoCodeBot.Catalog;
using PromoCodeBot.Storage;

namespace PromoCodeBot.Tests;

public sealed class LegacyDatabaseMigrationTests : IDisposable
{
    private const string FixtureKey = "promocodebot-legacy-fixture";
    private static readonly PromoGame Zzz = PromoGame.ZenlessZoneZero;
    private static readonly PromoGame Planet = PromoGame.PetitPlanet;
    private static readonly TimeZoneInfo Moscow = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");
    private readonly string directory = Directory.CreateTempSubdirectory("promocodebot-legacy-").FullName;
    private string DatabasePath => Path.Combine(directory, "bot.sqlite");

    [Fact]
    public void VersionTwelveKeepsSharedPlansAtDifferentPositions()
    {
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Storage", "catalog-v12.sqlite"), DatabasePath);
        var db = new SqliteDatabase(DatabasePath, "promocodebot-store-test-key");
        using var pool = db.CreateConnection();
        Assert.Equal(12L, ReadScalar(db, "PRAGMA user_version;"));
        db.Initialize(Moscow, Zzz, Planet);
        Assert.Null(ReadScalar(db, "PRAGMA foreign_key_check;"));
        Assert.Equal(2L, ReadScalar(db, "SELECT COUNT(*) FROM subscriptions;"));
        Assert.Equal(1L, ReadScalar(db, "SELECT COUNT(*) FROM delivery_payloads;"));
        Assert.Equal(1L, ReadScalar(db, "SELECT SUM(next_part) FROM delivery_plans;"));
        Assert.Equal(17L, ReadScalar(db, "SELECT local_hour FROM notification_hours;"));
        db.Initialize(Moscow, Zzz, Planet);
        var store = new PromoCodeStore(db, new TimerClock(new DateTimeOffset(2031, 4, 10, 0, 0, 0, TimeSpan.Zero)), Moscow);
        Assert.Equal(new DateTimeOffset(2031, 4, 11, 0, 0, 0, TimeSpan.Zero), store.ReadDelays(Zzz.Id)["game8"].RetryAfter);
        Assert.Equal(0L, ReadScalar(db, "SELECT COUNT(*) FROM pragma_table_info('subscriptions') WHERE name = 'format';"));
        var resumed = store.GetDeliveryPart((long)ReadScalar(db, "SELECT id FROM delivery_plans WHERE next_part = 1;")!)!;
        Assert.Contains("<code>SECOND</code>", resumed.Html);
        Assert.Contains("code=SECOND", resumed.Html);
        Assert.DoesNotContain("SAME", resumed.Html);
        var first = store.GetDeliveryPart((long)ReadScalar(db, "SELECT id FROM delivery_plans WHERE next_part = 0;")!)!;
        Assert.Contains("code=SAME", first.Html);
        Assert.Equal(0L, ReadScalar(db, "SELECT COUNT(*) FROM delivery_payloads WHERE body LIKE '%Link%';"));
        SqliteConnection.ClearPool(pool);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MigratesAnEncryptedVersionSevenDatabaseAndCanRetryAfterARollback(bool injectFailure)
    {
        // Generated with b5887cb using the old SqliteDatabase and PromoCodeStore APIs and synthetic data.
        // ZZZ has a saved delivery plan and Petit Planet has an unplanned welcome. Both use the code SAME.
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Storage", "catalog-v7.sqlite"), DatabasePath);
        var database = new SqliteDatabase(DatabasePath, FixtureKey);
        Assert.Equal(7L, ReadScalar(database, "PRAGMA user_version;"));
        Assert.Equal(2L, ReadScalar(database, "SELECT COUNT(*) FROM codes_game8;"));
        var seed = database.ReadScheduleSeed();

        if (injectFailure)
        {
            ReadScalar(database, """
                PRAGMA ignore_check_constraints = ON;
                UPDATE codes_game8 SET position = -1 WHERE game8_date_added IS NOT NULL;
                PRAGMA ignore_check_constraints = OFF;
                """);

            var failure = Assert.Throws<SqliteException>(() => database.Initialize(Moscow, Zzz, Planet));

            Assert.Equal(19, failure.SqliteErrorCode);
            Assert.Contains("position", failure.Message);
            Assert.Equal(7L, ReadScalar(database, "PRAGMA user_version;"));
            Assert.Equal(0L, ReadScalar(database, "SELECT COUNT(*) FROM sqlite_schema WHERE name = 'promo_codes';"));
            Assert.Equal(2L, ReadScalar(database, "SELECT COUNT(*) FROM codes_game8;"));
            Assert.Equal("12-08", ReadScalar(database, "SELECT game8_date_added FROM codes_game8 WHERE position = -1;"));
            Assert.Equal(2L, ReadScalar(database, "SELECT COUNT(*) FROM delivery_queue WHERE state = 'pending';"));
            ReadScalar(database, "UPDATE codes_game8 SET position = 0 WHERE position = -1;");
        }

        database.Initialize(Moscow, Zzz, Planet);

        var clock = new TimerClock(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero));
        var reopenedDatabase = new SqliteDatabase(DatabasePath, FixtureKey);
        var store = new PromoCodeStore(reopenedDatabase, clock, Moscow);
        Assert.Equal(13L, ReadScalar(reopenedDatabase, "PRAGMA user_version;"));
        Assert.Equal(0L, ReadScalar(reopenedDatabase, "SELECT COUNT(*) FROM sqlite_schema WHERE name = 'codes_game8';"));
        Assert.Null(ReadScalar(reopenedDatabase, "PRAGMA foreign_key_check;"));
        Assert.Equal(seed, reopenedDatabase.ReadScheduleSeed());

        var zzzCatalog = Assert.Single(store.GetCatalog(Zzz.Id).ActiveCodes);
        var planetCatalog = Assert.Single(store.GetCatalog(Planet.Id).ActiveCodes);
        Assert.Equal("SAME", zzzCatalog.Key);
        Assert.Equal("SAME", planetCatalog.Key);
        Assert.Equal("Polychrome ×120", Assert.Single(zzzCatalog.Rewards).DisplayText);
        Assert.Equal("Quartz ×3", Assert.Single(planetCatalog.Rewards).DisplayText);
        Assert.Null(zzzCatalog.SourceDateAdded);
        Assert.Equal("12-08", planetCatalog.SourceDateAdded);
        Assert.Equal("12-08", Assert.Single(store.GetLatestBatch(Planet.Id)!.ActiveCodes).SourceDateAdded);
        Assert.Equal(CheckResult.Succeeded, store.GetLatestCheck(Zzz.Id)?.Result);
        Assert.Equal(CheckResult.Succeeded, store.GetLatestCheck(Planet.Id)?.Result);

        var plan = Assert.IsType<DeliverySlot>(store.GetNextDeliveryPlan());
        var savedPart = Assert.IsType<DeliveryPart>(store.GetDeliveryPart(plan.Id));
        Assert.Equal(101L, savedPart.Subscription.ChatId);
        Assert.Equal(Zzz.Id, savedPart.Subscription.GameId);
        Assert.Contains("<code>SAME</code>", savedPart.Html);
        var welcome = Assert.Single(store.GetDueImmediateDeliveries(10));
        Assert.Equal(DeliveryKind.Welcome, welcome.Kind);
        Assert.Equal(202L, welcome.Subscription.ChatId);
        Assert.Equal(Planet.Id, welcome.Subscription.GameId);
        Assert.Equal("SAME", Assert.Single(welcome.Codes).Key);
    }

    private static object? ReadScalar(SqliteDatabase database, string sql)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    public void Dispose()
    {
        using var connection = new SqliteDatabase(DatabasePath, FixtureKey).CreateConnection();
        SqliteConnection.ClearPool(connection);
        File.Delete(DatabasePath);
        File.Delete(DatabasePath + "-wal");
        File.Delete(DatabasePath + "-shm");
        Directory.Delete(directory);
    }
}
