using Microsoft.Data.Sqlite;
using PromoCodeBot.Catalog;
using PromoCodeBot.Storage;

namespace PromoCodeBot.Tests;

public sealed class PromoCodeStoreTests : IDisposable
{
    private const string Pair = "zzz-game8";
    private const string OtherPair = "other-game8";
    private const long Chat = 9_000_000_001;
    private const long OtherChat = 9_000_000_002;
    private static readonly DateOnly FirstDay = new(2031, 4, 9);
    private static readonly PromoCodePair Game8 = PromoCodePair.ZenlessZoneZeroGame8;
    private static readonly PromoCodePair OtherGame = Game8 with { Id = OtherPair };
    private static readonly TimeZoneInfo Moscow = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");
    private readonly string path = Path.Combine(Path.GetTempPath(), $"promocodebot-tests-{Guid.NewGuid():N}", "bot.db");
    private readonly TestClock clock = new(new DateTimeOffset(2031, 4, 9, 0, 0, 0, TimeSpan.Zero));
    private readonly SqliteDatabase database;
    private readonly PromoCodeStore store;

    public PromoCodeStoreTests()
    {
        database = new SqliteDatabase(path);
        database.Initialize(Game8, OtherGame);
        store = new PromoCodeStore(database, clock, Moscow);
    }

    [Fact]
    public void FirstSnapshotQueuesActiveCodesForExistingSubscriptionsOfThisPair()
    {
        var text = store.Subscribe(Chat, Pair, SubscriptionFormat.Text);
        var link = store.Subscribe(OtherChat, Pair, SubscriptionFormat.Link);
        store.Subscribe(Chat, OtherPair, SubscriptionFormat.Link);
        Assert.True(text.Created);
        Assert.Equal(SubscriptionCatalogStatus.WaitingForFirstCheck, text.CatalogStatus);
        Assert.Null(store.GetCatalog(Pair).LastSuccessfulAt);
        Assert.Empty(store.GetDueDeliveries(10));

        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("ALPHA"), ExpiredStream())));

        var catalog = store.GetCatalog(Pair);
        Assert.Equal("ALPHA", Assert.Single(catalog.ActiveCodes).Key);
        Assert.Equal("EXPIRED", Assert.Single(catalog.ExpiredLivestreamCodes).Key);
        Assert.Equal(clock.Now, catalog.LastSuccessfulAt);
        Assert.Equal("Alternative codes", catalog.AlternativeCodesNote);
        var batch = Assert.IsType<BatchView>(store.GetLatestBatch(Pair));
        Assert.Equal(clock.Now, batch.DetectedAt);
        Assert.Equal("ALPHA", Assert.Single(batch.ActiveCodes).Key);
        var jobs = store.GetDueDeliveries(10);
        Assert.Equal([text.Subscription, link.Subscription], jobs.Select(job => job.Subscription));
        Assert.All(jobs, job =>
        {
            Assert.Equal(DeliveryKind.NewCodes, job.Kind);
            Assert.Equal(batch.Id, job.BatchId);
            Assert.Equal(1, job.PartNumber);
            Assert.Equal(new DeliveryCode("ALPHA", batch.Id), Assert.Single(job.Codes));
        });
    }

    [Fact]
    public void NotificationTimeIsPerChatAndAnAlreadyPassedTimeRollsOverToTomorrow()
    {
        const long laterChat = 9_000_000_003;
        const long newcomer = 9_000_000_004;
        var detectedAt = clock.Now.AddHours(7); // 10:00 in Moscow.
        Assert.True(store.SetNotificationTime(Chat, new TimeOnly(9, 0)));
        Assert.True(store.SetNotificationTime(OtherChat, new TimeOnly(10, 0)));
        Assert.True(store.SetNotificationTime(laterChat, new TimeOnly(11, 0)));
        store.Subscribe(Chat, Pair, SubscriptionFormat.Link);
        store.Subscribe(OtherChat, Pair, SubscriptionFormat.Text);
        store.Subscribe(laterChat, Pair, SubscriptionFormat.Text);
        clock.Now = detectedAt;

        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("ALPHA"))));
        Assert.Equal(OtherChat, Assert.Single(store.GetDueDeliveries(10)).Subscription.ChatId);

        store.SetNotificationTime(newcomer, new TimeOnly(9, 0));
        store.Subscribe(newcomer, Pair, SubscriptionFormat.Text);
        Assert.Equal(DeliveryKind.Welcome,
            Assert.Single(store.GetDueDeliveries(10), job => job.Subscription.ChatId == newcomer).Kind);

        clock.Now = detectedAt.AddHours(1);
        Assert.Contains(store.GetDueDeliveries(10), job => job.Subscription.ChatId == laterChat);
        Assert.DoesNotContain(store.GetDueDeliveries(10), job => job.Subscription.ChatId == Chat);

        clock.Now = detectedAt.AddHours(23).AddTicks(-1);
        Assert.DoesNotContain(store.GetDueDeliveries(10), job => job.Subscription.ChatId == Chat);
        clock.Now = detectedAt.AddHours(23);
        var reopened = new PromoCodeStore(database, clock, Moscow);
        Assert.Equal(new TimeOnly(9, 0), reopened.GetNotificationTime(Chat));
        Assert.Contains(reopened.GetDueDeliveries(10), job => job.Subscription.ChatId == Chat);
    }

    [Fact]
    public void ChangingThePreferenceReschedulesPendingBatchesAcrossPairs()
    {
        store.SetNotificationTime(Chat, new TimeOnly(16, 0));
        store.Subscribe(Chat, Pair, SubscriptionFormat.Text);
        store.Subscribe(Chat, OtherPair, SubscriptionFormat.Link);
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("ALPHA"))));
        Assert.True(store.ApplySnapshot(OtherPair, FirstDay, 1, Snapshot(Code("BETA"))));
        Assert.Empty(store.GetDueDeliveries(10));

        clock.Now = clock.Now.AddHours(1);
        Assert.True(store.SetNotificationTime(Chat, new TimeOnly(5, 0))); // Due at 02:00 UTC.
        Assert.Empty(store.GetDueDeliveries(10));
        clock.Now = clock.Now.AddHours(1);
        Assert.False(store.SetNotificationTime(Chat, new TimeOnly(5, 0)));
        Assert.Equal(2, store.GetDueDeliveries(10).Count);
        Assert.True(store.SetNotificationTime(Chat, new TimeOnly(16, 0)));
        Assert.Empty(store.GetDueDeliveries(10));
        Assert.True(store.SetNotificationTime(Chat, null));
        Assert.Null(store.GetNotificationTime(Chat));
        Assert.Equal(2, store.GetDueDeliveries(10).Count);
    }

    [Fact]
    public void EarlierNotificationTimeDoesNotOverrideAnExistingDeliveryDelay()
    {
        store.SetNotificationTime(Chat, new TimeOnly(16, 0));
        store.Subscribe(Chat, Pair, SubscriptionFormat.Text);
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("ALPHA"))));
        ReadScalar($"UPDATE delivery_queue SET next_attempt_utc = next_attempt_utc + {TimeSpan.TicksPerHour};");

        Assert.True(store.SetNotificationTime(Chat, null));
        Assert.Empty(store.GetDueDeliveries(10));

        clock.Now = clock.Now.AddHours(1);
        Assert.Single(store.GetDueDeliveries(10));
    }

    [Fact]
    public void DifferentSitesUseDifferentTablesAndGamesOnOneSiteShareItsTable()
    {
        var secondSource = Game8 with { Id = "zzz-source2", SourceId = "source2" };
        database.Initialize(Game8, OtherGame, secondSource);
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("SAME", 120))));
        Assert.True(store.ApplySnapshot(OtherPair, FirstDay, 1, Snapshot(Code("SAME", 15))));
        Assert.True(store.ApplySnapshot(secondSource.Id, FirstDay, 1, Snapshot(Code("SAME", 300))));

        Assert.Equal(2L, ReadScalar("SELECT count(*) FROM codes_game8;"));
        Assert.Equal(1L, ReadScalar("SELECT count(*) FROM codes_source2;"));
        Assert.Equal(300, Assert.Single(Assert.Single(store.GetCatalog(secondSource.Id).ActiveCodes).Rewards).Quantity);
        Assert.True(store.ApplySnapshot(secondSource.Id, AdvanceDay(), 1, Snapshot()));
        Assert.Equal(2L, ReadScalar("SELECT count(*) FROM codes_game8;"));
        Assert.Equal(0L, ReadScalar("SELECT count(*) FROM codes_source2;"));
        Assert.Throws<InvalidDataException>(() => database.Initialize(Game8 with { SourceId = "source2" }));
    }

    [Fact]
    public void MigrationMovesExistingCodesAndKeepsLinkedState()
    {
        var subscription = store.Subscribe(Chat, Pair, SubscriptionFormat.Link).Subscription;
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("ALPHA"))));
        var batch = store.GetLatestBatch(Pair)!;
        ReadScalar(
            """
            CREATE TABLE current_codes AS
            SELECT pair_id, code_key, code, region, rewards, sections, note, declared_expired,
                   expires_utc, expires_offset_minutes, appearance_batch_id, position FROM codes_game8;
            DROP TABLE codes_game8;
            DROP TABLE notification_preferences;
            ALTER TABLE delivery_queue DROP COLUMN available_utc;
            DROP INDEX pair_source;
            ALTER TABLE pairs DROP COLUMN source_id;
            PRAGMA user_version = 1;
            """);

        database.Initialize(Game8, OtherGame);

        Assert.Equal(2L, ReadScalar("PRAGMA user_version;"));
        Assert.Equal(0L, ReadScalar("SELECT count(*) FROM sqlite_schema WHERE name = 'current_codes';"));
        Assert.Equal(1L, ReadScalar("SELECT count(*) FROM codes_game8;"));
        Assert.Equal("ALPHA", Assert.Single(store.GetCatalog(Pair).ActiveCodes).Key);
        Assert.Equal(batch.Id, store.GetLatestBatch(Pair)?.Id);
        Assert.Equal(subscription, Assert.Single(store.GetSubscriptions(Chat)));
        Assert.Equal(batch.Id, Assert.Single(store.GetDueDeliveries(10)).BatchId);
        Assert.Equal(CheckResult.Succeeded, store.GetLatestCheck(Pair)?.Result);
        Assert.Null(ReadScalar("PRAGMA foreign_key_check;"));
    }

    [Fact]
    public void WelcomeUsesCurrentPairAndAnExistingSubscriptionDoesNotRequeueIt()
    {
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("OLD"), ExpiredStream())));
        Assert.True(store.ApplySnapshot(OtherPair, FirstDay, 1, Snapshot(Code("OTHER"))));
        var nextDay = AdvanceDay();
        Assert.True(store.ApplySnapshot(Pair, nextDay, 1, Snapshot(Code("OLD"), Code("NEW"), ExpiredStream())));

        var signup = store.Subscribe(Chat, Pair, SubscriptionFormat.Link);
        Assert.Equal(SubscriptionCatalogStatus.HasActiveCodes, signup.CatalogStatus);
        var welcome = Assert.Single(store.GetDueDeliveries(10));
        Assert.Equal(signup.Subscription, welcome.Subscription);
        Assert.Equal(DeliveryKind.Welcome, welcome.Kind);
        Assert.Null(welcome.BatchId);
        Assert.Equal(["OLD", "NEW"], welcome.Codes.Select(code => code.Key));
        Assert.NotEqual(welcome.Codes[0].AppearanceId, welcome.Codes[1].AppearanceId);

        var repeat = store.Subscribe(Chat, Pair, SubscriptionFormat.Text);
        Assert.False(repeat.Created);
        Assert.Equal(signup.Subscription, repeat.Subscription);
        Assert.False(store.ChangeFormat(OtherChat, Pair, signup.Subscription.Id, SubscriptionFormat.Text));
        Assert.True(store.ChangeFormat(Chat, Pair, signup.Subscription.Id, SubscriptionFormat.Text));
        Assert.Equal(SubscriptionFormat.Text, Assert.Single(store.GetDueDeliveries(10)).Subscription.Format);
        Assert.False(store.Unsubscribe(Chat, OtherPair, signup.Subscription.Id));
        Assert.True(store.Unsubscribe(Chat, Pair, signup.Subscription.Id));
        Assert.Empty(store.GetDueDeliveries(10));

        var again = store.Subscribe(Chat, Pair, SubscriptionFormat.Link);
        Assert.True(again.Created);
        Assert.NotEqual(signup.Subscription.Id, again.Subscription.Id);
        Assert.False(store.Unsubscribe(Chat, Pair, signup.Subscription.Id));
        Assert.Equal(["OLD", "NEW"], Assert.Single(store.GetDueDeliveries(10)).Codes.Select(code => code.Key));
    }

    [Fact]
    public void SuccessfulEmptySnapshotDiffersFromNoSnapshot()
    {
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot()));

        var signup = store.Subscribe(Chat, Pair, SubscriptionFormat.Text);

        Assert.Equal(SubscriptionCatalogStatus.NoActiveCodes, signup.CatalogStatus);
        Assert.NotNull(store.GetCatalog(Pair).LastSuccessfulAt);
        Assert.Null(store.GetLatestBatch(Pair));
        Assert.Empty(store.GetDueDeliveries(10));
    }

    [Fact]
    public void MetadataUpdatesAndDisappearanceKeepTheLatestBatchUntilAReappearance()
    {
        store.Subscribe(Chat, Pair, SubscriptionFormat.Text);
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("ALPHA"), Code("BETA"))));
        var first = store.GetLatestBatch(Pair)!;

        var secondDay = AdvanceDay();
        Assert.True(store.ApplySnapshot(Pair, secondDay, 1, Snapshot(Code("ALPHA"), Code("BETA"))));
        Assert.Single(store.GetDueDeliveries(10));

        Assert.True(store.ApplySnapshot(Pair, AdvanceDay(), 1, Snapshot(Code("alpha", 300, "(Asia Server)"))));
        var filtered = store.GetLatestBatch(Pair)!;
        Assert.Equal(first.Id, filtered.Id);
        Assert.Equal(first.DetectedAt, filtered.DetectedAt);
        var code = Assert.Single(filtered.ActiveCodes);
        Assert.Equal("alpha", code.Code);
        Assert.Equal("ALPHA", code.Key);
        Assert.Equal("(Asia Server)", code.Region);
        var reward = Assert.Single(code.Rewards);
        Assert.Equal(300, reward.Quantity);
        Assert.Equal(new Uri("https://example.test/reward"), reward.Url);
        Assert.Equal(new Uri("https://example.test/reward.png"), reward.ImageUrl);
        Assert.Single(store.GetDueDeliveries(10));

        var fourthDay = AdvanceDay();
        Assert.True(store.ApplySnapshot(Pair, fourthDay, 1, Snapshot(Code("alpha"), Code("beta"))));
        Assert.False(store.ApplySnapshot(Pair, fourthDay, 2, Snapshot(Code("OTHER"))));
        Assert.False(store.ApplySnapshot(Pair, secondDay, 2, Snapshot(Code("OTHER"))));
        var reappearance = store.GetLatestBatch(Pair)!;
        Assert.NotEqual(first.Id, reappearance.Id);
        Assert.Equal("BETA", Assert.Single(reappearance.ActiveCodes).Key);
        Assert.Equal(clock.Now, reappearance.DetectedAt);
        Assert.Collection(store.GetDueDeliveries(10),
            old => Assert.Contains(new DeliveryCode("BETA", first.Id), old.Codes),
            current => Assert.Equal(new DeliveryCode("BETA", reappearance.Id), Assert.Single(current.Codes)));
    }

    [Fact]
    public void StreamExpiryTakesEffectBetweenChecksAndAConfirmedExtensionQueuesItAgain()
    {
        store.Subscribe(Chat, Pair, SubscriptionFormat.Link);
        var expiry = clock.Now.AddHours(1).ToOffset(TimeSpan.FromHours(8));
        var stream = Code("STREAM") with { Sections = PromoCodeSection.Livestream, ExpiresAt = expiry, Note = "UTC+8" };
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(stream)));
        var initialBatch = store.GetLatestBatch(Pair)!;
        Assert.Single(initialBatch.ActiveCodes);

        clock.Now = expiry.ToUniversalTime();
        Assert.Empty(store.GetCatalog(Pair).ActiveCodes);
        var expired = Assert.Single(store.GetCatalog(Pair).ExpiredLivestreamCodes);
        Assert.Equal(TimeSpan.FromHours(8), expired.ExpiresAt?.Offset);
        Assert.Equal("UTC+8", expired.Note);
        Assert.Equal(initialBatch.Id, store.GetLatestBatch(Pair)?.Id);
        Assert.Empty(store.GetLatestBatch(Pair)!.ActiveCodes);
        Assert.Equal(SubscriptionCatalogStatus.NoActiveCodes, store.Subscribe(OtherChat, Pair, SubscriptionFormat.Text).CatalogStatus);
        Assert.Single(store.GetDueDeliveries(10));

        Assert.True(store.ApplySnapshot(Pair, AdvanceDay(), 1, Snapshot(stream with { ExpiresAt = expiry.AddDays(2) })));
        Assert.NotEqual(initialBatch.Id, store.GetLatestBatch(Pair)?.Id);
        Assert.Single(store.GetLatestBatch(Pair)!.ActiveCodes);
        Assert.Equal(3, store.GetDueDeliveries(10).Count);
    }

    [Fact]
    public void FailurePreservesSnapshotAndTheNextAttemptAcrossDatabaseInitialization()
    {
        store.Subscribe(Chat, Pair, SubscriptionFormat.Link);
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("ALPHA"))));
        var lastSuccessfulAt = store.GetCatalog(Pair).LastSuccessfulAt;
        var batch = store.GetLatestBatch(Pair)!;
        var job = Assert.Single(store.GetDueDeliveries(10));
        var nextDay = AdvanceDay();
        var retryAt = clock.Now.AddHours(1);
        Assert.True(store.RecordCheckFailure(Pair, nextDay, 1, retryAt, "Game8 returned HTTP 202."));
        Assert.False(store.RecordCheckFailure(Pair, nextDay, 1, retryAt.AddHours(1), "Stale failure"));

        var reopenedDatabase = new SqliteDatabase(path);
        reopenedDatabase.Initialize(Game8, OtherGame);
        var reopened = new PromoCodeStore(reopenedDatabase, clock, Moscow);

        Assert.Equal(2L, ReadScalar("PRAGMA user_version;"));
        Assert.Null(ReadScalar("PRAGMA foreign_key_check;"));
        Assert.Equal(SubscriptionFormat.Link, Assert.Single(reopened.GetSubscriptions(Chat)).Format);
        Assert.Equal(lastSuccessfulAt, reopened.GetCatalog(Pair).LastSuccessfulAt);
        Assert.Equal(batch.Id, reopened.GetLatestBatch(Pair)?.Id);
        Assert.Equal(job.Id, Assert.Single(reopened.GetDueDeliveries(10)).Id);
        Assert.Equal(new CheckCycle(nextDay, 1, clock.Now, retryAt, CheckResult.Retry, "Game8 returned HTTP 202."),
            reopened.GetLatestCheck(Pair));

        clock.Now = retryAt;
        Assert.True(reopened.ApplySnapshot(Pair, nextDay, 2, Snapshot(Code("ALPHA"))));
        Assert.Equal(new CheckCycle(nextDay, 2, retryAt, null, CheckResult.Succeeded, null), reopened.GetLatestCheck(Pair));
        Assert.Equal(retryAt, reopened.GetCatalog(Pair).LastSuccessfulAt);
        Assert.Single(reopened.GetDueDeliveries(10));
    }

    [Fact]
    public async Task ConcurrentSubscribeAndSnapshotQueueEveryActiveCodeExactlyOnce()
    {
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("OLD"))));
        var nextDay = AdvanceDay();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscribe = Task.Run(async () =>
        {
            await start.Task;
            return store.Subscribe(Chat, Pair, SubscriptionFormat.Link);
        }, TestContext.Current.CancellationToken);
        var refresh = Task.Run(async () =>
        {
            await start.Task;
            return store.ApplySnapshot(Pair, nextDay, 1, Snapshot(Code("OLD"), Code("NEW")));
        }, TestContext.Current.CancellationToken);

        start.SetResult();

        Assert.True((await subscribe).Created);
        Assert.True(await refresh);
        var deliveries = store.GetDueDeliveries(10);
        Assert.All(deliveries, delivery => Assert.Equal(Chat, delivery.Subscription.ChatId));
        Assert.Equal(["NEW", "OLD"], deliveries.SelectMany(job => job.Codes).Select(code => code.Key).Order());
        Assert.Contains("OLD", Assert.Single(deliveries, job => job.Kind == DeliveryKind.Welcome).Codes.Select(code => code.Key));
    }

    [Fact]
    public void FailureToQueueRollsBackSnapshotAndCycleCompletion()
    {
        store.Subscribe(Chat, Pair, SubscriptionFormat.Text);
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("OLD"))));
        var nextDay = AdvanceDay();
        ReadScalar(
            """
            CREATE TRIGGER reject_delivery BEFORE INSERT ON delivery_queue
            BEGIN SELECT RAISE(ABORT, 'queue write failed'); END;
            """);

        Assert.Throws<SqliteException>(() => store.ApplySnapshot(Pair, nextDay, 1, Snapshot(Code("NEW"))));

        Assert.Equal("OLD", Assert.Single(store.GetCatalog(Pair).ActiveCodes).Key);
        Assert.Equal("OLD", Assert.Single(store.GetLatestBatch(Pair)!.ActiveCodes).Key);
        Assert.Equal("OLD", Assert.Single(Assert.Single(store.GetDueDeliveries(10)).Codes).Key);
        Assert.Equal(FirstDay, store.GetLatestCheck(Pair)?.Date);
        ReadScalar("DROP TRIGGER reject_delivery;");
        Assert.True(store.ApplySnapshot(Pair, nextDay, 1, Snapshot(Code("NEW"))));
    }

    [Fact]
    public void FailureToQueueWelcomeRollsBackSignup()
    {
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("OLD"))));
        ReadScalar(
            """
            CREATE TRIGGER reject_welcome BEFORE INSERT ON delivery_queue
            BEGIN SELECT RAISE(ABORT, 'queue write failed'); END;
            """);

        Assert.Throws<SqliteException>(() => store.Subscribe(Chat, Pair, SubscriptionFormat.Text));

        Assert.Empty(store.GetSubscriptions(Chat));
        Assert.Empty(store.GetDueDeliveries(10));
    }

    private object? ReadScalar(string sql)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private string ConnectionString => new SqliteConnectionStringBuilder { DataSource = path, ForeignKeys = true }.ToString();

    private DateOnly AdvanceDay()
    {
        clock.Now = clock.Now.AddDays(1);
        return DateOnly.FromDateTime(clock.Now.UtcDateTime);
    }

    private static PromoCodeSnapshot Snapshot(params PromoCode[] codes) => new(codes, "Alternative codes");

    private static PromoCode Code(string value, int quantity = 120, string? region = null) =>
        new(value, value.ToUpperInvariant(), region,
            [new PromoCodeReward("Polychrome", quantity, new Uri("https://example.test/reward"), new Uri("https://example.test/reward.png"))],
            PromoCodeSection.Active, Note: null, ExpiresAt: null, DeclaredExpired: false);

    private static PromoCode ExpiredStream() =>
        Code("EXPIRED") with { Sections = PromoCodeSection.Livestream, DeclaredExpired = true };

    public void Dispose()
    {
        using var connection = new SqliteConnection(ConnectionString);
        SqliteConnection.ClearPool(connection);
        File.Delete(path);
        File.Delete(path + "-wal");
        File.Delete(path + "-shm");
        Directory.Delete(Path.GetDirectoryName(path)!);
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
