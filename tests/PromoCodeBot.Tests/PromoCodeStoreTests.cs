using Microsoft.Data.Sqlite;
using PromoCodeBot.Catalog;
using PromoCodeBot.Scheduling;
using PromoCodeBot.Storage;
using PromoCodeBot.Telegram;

namespace PromoCodeBot.Tests;

public sealed class PromoCodeStoreTests : IDisposable
{
    private const string DatabaseKey = "promocodebot-store-test-key";
    private const string Pair = "zzz";
    private const string OtherPair = "other-game8";
    private const long Chat = 9_000_000_001;
    private const long OtherChat = 9_000_000_002;
    private static readonly DateOnly FirstDay = new(2031, 4, 9);
    private static readonly PromoGame Game8 = PromoGame.ZenlessZoneZero;
    private static readonly PromoGame PetitPlanet = PromoGame.PetitPlanet;
    private static readonly PromoGame OtherGame = Game8 with { Id = OtherPair };
    private static readonly PromoGame OtherSource = Game8 with { Id = "zzz-source2" };
    private static readonly TimeZoneInfo Moscow = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");
    private readonly string path = Path.Combine(Path.GetTempPath(), $"promocodebot-tests-{Guid.NewGuid():N}", "bot.db");
    private readonly TestClock clock = new(new DateTimeOffset(2031, 4, 9, 0, 0, 0, TimeSpan.Zero));
    private readonly SqliteDatabase database;
    private readonly PromoCodeStore store;

    public PromoCodeStoreTests()
    {
        database = new SqliteDatabase(path, DatabaseKey);
        database.Initialize(Moscow, Game8, OtherGame);
        store = new PromoCodeStore(database, clock, Moscow);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MergeIsIndependentOfArrivalOrder(bool reverse)
    {
        var sites = new[]
        {
            ("game8", Snapshot(Code("ALPHA"), Code("BETA")) with { ArchivedKeys = ["GAMMA", "OLD"] }),
            ("prydwen", Snapshot(Code("beta"), Code("GAMMA")))
        };
        var merged = CatalogMerge.Combine(reverse ? sites.Reverse() : sites, clock.Now);
        Assert.Equal(["ALPHA", "BETA", "GAMMA"], merged.Codes.Where(c => c.IsActiveAt(clock.Now)).Select(c => c.Key));
        var beta = Assert.Single(merged.Codes, c => c.Key == "BETA");
        Assert.Equal(["game8", "prydwen"], beta.Sources);
        Assert.Equal(120, Assert.Single(beta.Rewards).Quantity);
        Assert.True(Assert.Single(merged.Codes, c => c.Key == "OLD").DeclaredExpired);
    }

    [Fact]
    public void PartialSiteResponsePreservesCompleteRewardsAndSections()
    {
        store.Subscribe(Chat, Pair);
        var original = Code("ALPHA") with
        {
            Rewards = [new("Polychrome", 120, null), new("Denny", 5000, null)],
            Sections = PromoCodeSection.Livestream
        };
        var first = CatalogMerge.Combine([("game8", Snapshot(original))], clock.Now);
        store.ApplySnapshot(Pair, FirstDay, 1, first);
        var batch = store.GetLatestBatch(Pair)!.Id;

        var partial = CatalogMerge.Combine([("prydwen", Snapshot(Code("alpha")))], clock.Now);
        store.ApplySnapshot(Pair, AdvanceDay(), 1, partial);
        var current = store.GetLatestBatch(Pair)!;
        Assert.Equal(batch, current.Id);
        var code = Assert.Single(current.ActiveCodes);
        Assert.Equal(original.Rewards, code.Rewards);
        Assert.Equal(PromoCodeSection.Active | PromoCodeSection.Livestream, code.Sections);
        Assert.Equal(["game8", "prydwen"], code.Sources);
        Assert.Single(store.GetDueImmediateDeliveries(10));
    }

    [Fact]
    public void ArchivesRetainAllSourcesAndEarliestKnownExpiryWins()
    {
        var deadline = clock.Now.AddHours(1);
        var first = Snapshot(Code("ALPHA") with { ExpiresAt = deadline }) with { ArchivedKeys = ["OLD"] };
        var second = Snapshot(Code("alpha") with { ExpiresAt = deadline.AddDays(1) });
        store.ApplySnapshot(Pair, FirstDay, 1, CatalogMerge.Combine([("game8", first), ("prydwen", second)], clock.Now));
        Assert.Equal(deadline, Assert.Single(store.GetCatalog(Pair).ActiveCodes).ExpiresAt);
        clock.Now = deadline;
        store.ApplySnapshot(Pair, FirstDay.AddDays(1), 1,
            CatalogMerge.Combine([("prydwen", Snapshot(Code("OLD"), Code("ALPHA")))], clock.Now));
        Assert.Empty(store.GetCatalog(Pair).ActiveCodes);
        Assert.Equal("""["game8","prydwen"]""", ReadScalar("SELECT sources FROM promo_codes WHERE code_key = 'OLD';"));
    }

    [Fact]
    public void AdditionalSiteDoesNotRequeueOrEraseMissingCodes()
    {
        store.Subscribe(Chat, Pair);
        store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("ALPHA") with { Sources = ["game8"] }, Code("BETA")));
        var batch = store.GetLatestBatch(Pair)!.Id;
        store.ApplySnapshot(Pair, AdvanceDay(), 1, Snapshot(Code("alpha") with { Sources = ["prydwen"] }));
        var codes = store.GetCatalog(Pair).ActiveCodes;
        Assert.Equal(2, codes.Count);
        Assert.Equal(["game8", "prydwen"], Assert.Single(codes, c => c.Key == "ALPHA").Sources);
        Assert.Equal(batch, store.GetLatestBatch(Pair)!.Id);
        Assert.Single(store.GetDueImmediateDeliveries(10));
    }

    [Fact]
    public void DatabaseRequiresTheCorrectKeyAndHasNoPlaintextSqliteHeader()
    {
        var seed = database.ReadScheduleSeed();
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            Span<byte> header = stackalloc byte[16];
            file.ReadExactly(header);
            Assert.False(header.SequenceEqual("SQLite format 3\0"u8));
        }

        foreach (var password in new[] { "", "wrong-test-key" })
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                Password = password
            }.ToString());
            var error = Assert.Throws<SqliteException>(() =>
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT jitter_seed FROM schedule_settings;";
                command.ExecuteScalar();
            });
            Assert.Equal(26, error.SqliteErrorCode);
        }

        Assert.Equal(seed, database.ReadScheduleSeed());
    }

    [Fact]
    public void FirstSnapshotQueuesActiveCodesForExistingSubscriptionsOfThisPair()
    {
        var text = store.Subscribe(Chat, Pair);
        var link = store.Subscribe(OtherChat, Pair);
        store.Subscribe(Chat, OtherPair);
        Assert.True(text.Created);
        Assert.Equal(SubscriptionCatalogStatus.WaitingForFirstCheck, text.CatalogStatus);
        Assert.Null(store.GetCatalog(Pair).LastSuccessfulAt);
        Assert.Empty(store.GetDueImmediateDeliveries(10));

        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("ALPHA"), ExpiredStream())));

        var catalog = store.GetCatalog(Pair);
        Assert.Equal("ALPHA", Assert.Single(catalog.ActiveCodes).Key);
        Assert.Equal(1L, ReadScalar("SELECT declared_expired FROM promo_codes WHERE code_key = 'EXPIRED';"));
        Assert.Equal(clock.Now, catalog.LastSuccessfulAt);
        Assert.Equal("Alternative codes", catalog.AlternativeCodesNote);
        var batch = Assert.IsType<BatchView>(store.GetLatestBatch(Pair));
        Assert.Equal(clock.Now, batch.DetectedAt);
        Assert.Equal("ALPHA", Assert.Single(batch.ActiveCodes).Key);
        var jobs = store.GetDueImmediateDeliveries(10);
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
        Assert.True(store.SetNotificationHour(Chat, 9));
        Assert.True(store.SetNotificationHour(OtherChat, 10));
        Assert.True(store.SetNotificationHour(laterChat, 11));
        store.Subscribe(Chat, Pair);
        store.Subscribe(OtherChat, Pair);
        store.Subscribe(laterChat, Pair);
        clock.Now = detectedAt;

        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("ALPHA"))));
        Assert.Empty(store.GetDueImmediateDeliveries(10));
        Assert.Equal(OtherChat, Assert.Single(store.GetDueHourlyDeliveries(clock.Now)).Subscription.ChatId);

        store.SetNotificationHour(newcomer, 9);
        store.Subscribe(newcomer, Pair);
        Assert.Equal(DeliveryKind.Welcome,
            Assert.Single(store.GetDueImmediateDeliveries(10), job => job.Subscription.ChatId == newcomer).Kind);

        clock.Now = detectedAt.AddHours(1);
        Assert.Contains(store.GetDueHourlyDeliveries(clock.Now), group => group.Subscription.ChatId == laterChat);
        Assert.DoesNotContain(store.GetDueHourlyDeliveries(clock.Now), group => group.Subscription.ChatId == Chat);

        clock.Now = detectedAt.AddHours(23).AddTicks(-1);
        Assert.DoesNotContain(store.GetDueHourlyDeliveries(clock.Now), group => group.Subscription.ChatId == Chat);
        clock.Now = detectedAt.AddHours(23);
        var reopened = new PromoCodeStore(database, clock, Moscow);
        Assert.Equal(9, reopened.GetNotificationHour(Chat));
        Assert.Contains(reopened.GetDueHourlyDeliveries(clock.Now), group => group.Subscription.ChatId == Chat);
    }

    [Fact]
    public void ChangingThePreferenceReschedulesPendingBatchesAcrossPairs()
    {
        store.SetNotificationHour(Chat, 16);
        store.Subscribe(Chat, Pair);
        store.Subscribe(Chat, OtherPair);
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("ALPHA"))));
        Assert.True(store.ApplySnapshot(OtherPair, FirstDay, 1, Snapshot(Code("BETA"))));
        Assert.Empty(store.GetDueImmediateDeliveries(10));

        clock.Now = clock.Now.AddHours(1);
        Assert.True(store.SetNotificationHour(Chat, 5)); // Due at 02:00 UTC.
        Assert.Empty(store.GetDueImmediateDeliveries(10));
        clock.Now = clock.Now.AddHours(1);
        Assert.False(store.SetNotificationHour(Chat, 5));
        Assert.Equal(2, store.GetDueHourlyDeliveries(clock.Now).Count);
        Assert.True(store.SetNotificationHour(Chat, 16));
        Assert.Empty(store.GetDueImmediateDeliveries(10));
        Assert.True(store.SetNotificationHour(Chat, null));
        Assert.Null(store.GetNotificationHour(Chat));
        Assert.Equal(2, store.GetDueImmediateDeliveries(10).Count);
    }

    [Fact]
    public void EarlierNotificationTimeDoesNotOverrideAnExistingDeliveryDelay()
    {
        store.SetNotificationHour(Chat, 16);
        store.Subscribe(Chat, Pair);
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("ALPHA"))));
        ReadScalar($"UPDATE delivery_queue SET retry_after_utc = {clock.Now.AddHours(1).UtcTicks};");

        Assert.True(store.SetNotificationHour(Chat, null));
        Assert.Empty(store.GetDueImmediateDeliveries(10));

        clock.Now = clock.Now.AddHours(1);
        Assert.Single(store.GetDueImmediateDeliveries(10));
        Assert.Empty(store.GetDueHourlyDeliveries(clock.Now));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(24)]
    public void NotificationHourMustBeWithinOneDay(int hour) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => store.SetNotificationHour(Chat, hour));

    [Fact]
    public async Task HourlyQueueGroupsMissedBatchesAndWaitsForTheNextLocalHour()
    {
        store.SetNotificationHour(Chat, 4);
        store.SetNotificationHour(OtherChat, 6);
        store.Subscribe(Chat, Pair);
        store.Subscribe(OtherChat, Pair);
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("ALPHA"))));
        Assert.True(store.ApplySnapshot(Pair, AdvanceDay(), 1, Snapshot(Code("ALPHA"), Code("BETA"))));
        var runnerClock = new TimerClock(clock.Now.AddHours(2).AddMinutes(15)); // 05:15 in Moscow.
        var queue = new HourlyNotificationQueue(store, runnerClock, Moscow);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(10));
        var received = new List<HourlyDeliveryGroup>();
        var dispatch = queue.RunAsync((group, _) =>
        {
            received.Add(group);
            foreach (var delivery in group.Deliveries)
            {
                ReadScalar($"UPDATE delivery_queue SET state = 'delivered' WHERE id = {delivery.Id};");
            }

            return Task.CompletedTask;
        }, stop.Token);

        try
        {
            // Both chats have work left from the previous day. The later chat's new batch is still waiting for 06:00.
            var firstWait = await runnerClock.Timers.Reader.ReadAsync(stop.Token);
            Assert.Equal(TimeSpan.FromMinutes(45), firstWait.DueAfter);
            Assert.Collection(received,
                group =>
                {
                    Assert.Equal(Chat, group.Subscription.ChatId);
                    Assert.Equal(["ALPHA", "BETA"], group.Deliveries.SelectMany(job => job.Codes).Select(code => code.Key));
                },
                group =>
                {
                    Assert.Equal(OtherChat, group.Subscription.ChatId);
                    Assert.Equal("ALPHA", Assert.Single(Assert.Single(group.Deliveries).Codes).Key);
                });

            runnerClock.Now = runnerClock.Now.AddMinutes(45);
            firstWait.Fire();
            var secondWait = await runnerClock.Timers.Reader.ReadAsync(stop.Token);
            Assert.Equal(TimeSpan.FromHours(1), secondWait.DueAfter);
            var current = received[2];
            Assert.Equal(OtherChat, current.Subscription.ChatId);
            Assert.Equal("BETA", Assert.Single(Assert.Single(current.Deliveries).Codes).Key);
            Assert.Equal(3, received.Count);
            Assert.Empty(store.GetDueImmediateDeliveries(10));
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatch);
        }
    }

    [Fact]
    public void MigrationRoundsLegacyPreferencesAndPendingSlotsUpToTheNextHour()
    {
        store.SetNotificationHour(Chat, 19);
        store.SetNotificationHour(OtherChat, 23);
        store.Subscribe(Chat, Pair);
        store.Subscribe(OtherChat, Pair);
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("ALPHA"))));
        RestoreVersionTwoQueueSchema();
        ReadScalar(
            $"""
            UPDATE notification_preferences SET local_time_ticks = local_time_ticks + {TimeSpan.FromMinutes(40).Ticks};
            UPDATE delivery_queue SET available_utc = available_utc + {TimeSpan.FromMinutes(40).Ticks};
            """);

        database.Initialize(Moscow, Game8, OtherGame);

        Assert.Equal(20, store.GetNotificationHour(Chat));
        Assert.Equal(0, store.GetNotificationHour(OtherChat));
        clock.Now = clock.Now.AddHours(17).AddTicks(-1);
        Assert.Empty(store.GetDueHourlyDeliveries(clock.Now));
        clock.Now = clock.Now.AddTicks(1);
        Assert.Equal(Chat, Assert.Single(store.GetDueHourlyDeliveries(clock.Now)).Subscription.ChatId);
        clock.Now = clock.Now.AddHours(4);
        Assert.Contains(store.GetDueHourlyDeliveries(clock.Now), group => group.Subscription.ChatId == OtherChat);
    }

    [Fact]
    public void CodesInTheSharedTableAreIsolatedByGame()
    {
        database.Initialize(Moscow, Game8, OtherGame, OtherSource);
        var game8Subscription = store.Subscribe(Chat, Pair).Subscription;
        var otherSubscription = store.Subscribe(Chat, OtherSource.Id).Subscription;
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("SAME", 120))));
        Assert.True(store.ApplySnapshot(OtherPair, FirstDay, 1, Snapshot(Code("SAME", 15))));
        Assert.True(store.ApplySnapshot(OtherSource.Id, FirstDay, 1, Snapshot(Code("SAME", 300))));

        Assert.Equal(3L, ReadScalar("SELECT count(*) FROM promo_codes WHERE code_key = 'SAME';"));
        Assert.Equal(0L, ReadScalar("SELECT count(*) FROM sqlite_schema WHERE name GLOB 'codes_*';"));
        Assert.Equal(300, Assert.Single(Assert.Single(store.GetCatalog(OtherSource.Id).ActiveCodes).Rewards).Quantity);
        var jobs = store.GetDueImmediateDeliveries(10);
        Assert.Equal([game8Subscription, otherSubscription], jobs.Select(job => job.Subscription));
        Assert.NotEqual(jobs[0].BatchId, jobs[1].BatchId);
        Assert.True(store.ApplySnapshot(OtherSource.Id, AdvanceDay(), 1, Snapshot() with { ArchivedKeys = ["SAME"] }));
        Assert.Empty(store.GetCatalog(OtherSource.Id).ActiveCodes);
        Assert.Equal(3L, ReadScalar("SELECT count(*) FROM promo_codes WHERE code_key = 'SAME';"));
        Assert.Equal(OtherSource.Id, ReadScalar("SELECT game_id FROM promo_codes WHERE declared_expired = 1 AND code_key = 'SAME';"));
        Assert.Equal(120, Assert.Single(Assert.Single(store.GetCatalog(Pair).ActiveCodes).Rewards).Quantity);
    }

    [Fact]
    public void MigrationMovesExistingCodesAndKeepsLinkedState()
    {
        var subscription = store.Subscribe(Chat, Pair).Subscription;
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("ALPHA"))));
        var batch = store.GetLatestBatch(Pair)!;
        RestoreVersionTwoQueueSchema();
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

        database.Initialize(Moscow, Game8, OtherGame);

        Assert.Equal(13L, ReadScalar("PRAGMA user_version;"));
        Assert.Equal(0L, ReadScalar("SELECT count(*) FROM sqlite_schema WHERE name = 'current_codes';"));
        Assert.Equal(1L, ReadScalar("SELECT count(*) FROM promo_codes WHERE declared_expired = 0;"));
        Assert.Equal("ALPHA", Assert.Single(store.GetCatalog(Pair).ActiveCodes).Key);
        Assert.Equal(batch.Id, store.GetLatestBatch(Pair)?.Id);
        Assert.Equal(subscription, Assert.Single(store.GetSubscriptions(Chat)));
        Assert.Equal(batch.Id, Assert.Single(store.GetDueImmediateDeliveries(10)).BatchId);
        Assert.Equal(CheckResult.Succeeded, store.GetLatestCheck(Pair)?.Result);
        Assert.Null(ReadScalar("PRAGMA foreign_key_check;"));
    }

    [Fact]
    public void MigrationCombinesLegacySourceTablesAndRetainsPendingDeliveries()
    {
        database.Initialize(Moscow, Game8, OtherSource);
        var zzzSubscription = store.Subscribe(Chat, Pair).Subscription;
        var secondSubscription = store.Subscribe(OtherChat, OtherSource.Id).Subscription;
        var stream = ExpiredStream() with
        {
            ExpiresAt = clock.Now.ToOffset(TimeSpan.FromHours(8)).AddDays(-1),
            Note = "Expired on Game8"
        };
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("SAME") with { SourceDateAdded = "12-08" }, stream)));
        Assert.True(store.ApplySnapshot(OtherSource.Id, FirstDay, 1, Snapshot(Code("SAME", 35))));
        var seed = database.ReadScheduleSeed();
        var check = store.GetLatestCheck(Pair);
        var jobs = store.GetDueImmediateDeliveries(10);
        Assert.Equal([zzzSubscription, secondSubscription], jobs.Select(job => job.Subscription));
        store.PlanDelivery([jobs[0]], (_, items) => new DeliveryDraft("Heading",
            [[new DeliveryFragment(Assert.Single(items).Identity, "<code>SAME</code>")]]));
        var savedPlan = Assert.IsType<DeliverySlot>(store.GetNextDeliveryPlan());
        var planPart = Assert.IsType<DeliveryPart>(store.GetDeliveryPart(savedPlan.Id));
        RestoreVersionSevenCatalog("game8", "source2");

        using var connection = database.CreateConnection();
        SqliteConnection.ClearPool(connection);
        var reopenedDatabase = new SqliteDatabase(path, DatabaseKey);
        Assert.Throws<InvalidDataException>(() => reopenedDatabase.Initialize(Moscow, Game8));
        Assert.Equal(7L, ReadScalar("PRAGMA user_version;"));
        reopenedDatabase.Initialize(Moscow, Game8, OtherGame, OtherSource);
        var reopened = new PromoCodeStore(reopenedDatabase, clock, Moscow);

        var catalog = reopened.GetCatalog(Pair);
        Assert.Equal("12-08", Assert.Single(catalog.ActiveCodes).SourceDateAdded);
        Assert.Equal(stream.ExpiresAt!.Value.UtcTicks, ReadScalar("SELECT expires_utc FROM promo_codes WHERE code_key = 'EXPIRED';"));
        Assert.Equal(480L, ReadScalar("SELECT expires_offset_minutes FROM promo_codes WHERE code_key = 'EXPIRED';"));
        Assert.Equal(stream.Note, ReadScalar("SELECT note FROM promo_codes WHERE code_key = 'EXPIRED' AND declared_expired = 1;"));
        Assert.Equal(35, Assert.Single(Assert.Single(reopened.GetCatalog(OtherSource.Id).ActiveCodes).Rewards).Quantity);
        Assert.Equal(jobs[0].BatchId, reopened.GetLatestBatch(Pair)?.Id);
        Assert.Equal(jobs[1].BatchId, reopened.GetLatestBatch(OtherSource.Id)?.Id);
        Assert.Equal(jobs[1].Id, Assert.Single(reopened.GetDueImmediateDeliveries(10)).Id);
        Assert.Equal(savedPlan, reopened.GetNextDeliveryPlan());
        Assert.Equal(planPart, reopened.GetDeliveryPart(savedPlan.Id));
        Assert.Equal(check, reopened.GetLatestCheck(Pair));
        Assert.Equal(seed, reopenedDatabase.ReadScheduleSeed());
        Assert.Equal(13L, ReadScalar("PRAGMA user_version;"));
        Assert.Equal(0L, ReadScalar("SELECT count(*) FROM sqlite_schema WHERE name GLOB 'codes_*';"));
        Assert.Null(ReadScalar("PRAGMA foreign_key_check;"));
    }

    [Fact]
    public void MigrationFromEncryptedVersionSixPreservesZzzAndPersistsDatesAcrossRestarts()
    {
        var oldSubscription = store.Subscribe(Chat, Pair).Subscription;
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("ZZZCODE"))));
        var seed = database.ReadScheduleSeed();
        RestoreVersionSevenCatalog("game8");
        ReadScalar(
            """
            ALTER TABLE codes_game8 DROP COLUMN game8_date_added;
            PRAGMA user_version = 6;
            """);

        database.Initialize(Moscow, Game8, PetitPlanet, OtherGame);
        Assert.Null(Assert.Single(store.GetCatalog(Pair).ActiveCodes).SourceDateAdded);
        Assert.Equal(oldSubscription, Assert.Single(store.GetSubscriptions(Chat)));
        Assert.Equal(oldSubscription, Assert.Single(store.GetDueImmediateDeliveries(10)).Subscription);
        Assert.Empty(store.GetCatalog(PetitPlanet.Id).ActiveCodes);
        Assert.True(store.ApplySnapshot(PetitPlanet.Id, FirstDay, 1, Snapshot(Code("PLANET") with { SourceDateAdded = "02-29" })));

        using var connection = database.CreateConnection();
        SqliteConnection.ClearPool(connection);
        var reopenedDatabase = new SqliteDatabase(path, DatabaseKey);
        reopenedDatabase.Initialize(Moscow, Game8, PetitPlanet, OtherGame);
        var reopened = new PromoCodeStore(reopenedDatabase, clock, Moscow);

        Assert.Equal(13L, ReadScalar("PRAGMA user_version;"));
        Assert.Equal(1L, ReadScalar("SELECT count(*) FROM pragma_table_info('promo_codes') WHERE name = 'source_date_added' AND [notnull] = 0;"));
        Assert.Equal(seed, reopenedDatabase.ReadScheduleSeed());
        Assert.Equal("02-29", Assert.Single(reopened.GetCatalog(PetitPlanet.Id).ActiveCodes).SourceDateAdded);
        Assert.Equal("02-29", Assert.Single(reopened.GetLatestBatch(PetitPlanet.Id)!.ActiveCodes).SourceDateAdded);
        Assert.Null(ReadScalar("PRAGMA foreign_key_check;"));
    }

    [Fact]
    public void SharedGame8CodeKeysDatesAndQueuesStayIsolatedByGame()
    {
        database.Initialize(Moscow, Game8, PetitPlanet, OtherGame);
        var zzzSubscription = store.Subscribe(Chat, Pair).Subscription;
        var planetSubscription = store.Subscribe(Chat, PetitPlanet.Id).Subscription;
        var planetCode = Code("SAME", 10) with { SourceDateAdded = "12-08" };

        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("SAME", 120))));
        Assert.True(store.ApplySnapshot(PetitPlanet.Id, FirstDay, 1, Snapshot(planetCode)));

        Assert.Equal(2L, ReadScalar("SELECT count(*) FROM promo_codes WHERE code_key = 'SAME';"));
        Assert.Equal([zzzSubscription, planetSubscription], store.GetSubscriptions(Chat).OrderBy(subscription => subscription.Id));
        Assert.Equal(120, Assert.Single(Assert.Single(store.GetCatalog(Pair).ActiveCodes).Rewards).Quantity);
        Assert.Equal(10, Assert.Single(Assert.Single(store.GetCatalog(PetitPlanet.Id).ActiveCodes).Rewards).Quantity);
        var zzzBatch = Assert.IsType<BatchView>(store.GetLatestBatch(Pair));
        var planetBatch = Assert.IsType<BatchView>(store.GetLatestBatch(PetitPlanet.Id));
        Assert.NotEqual(zzzBatch.Id, planetBatch.Id);
        var jobs = store.GetDueImmediateDeliveries(10);
        Assert.Equal([zzzSubscription, planetSubscription], jobs.Select(job => job.Subscription));
        Assert.Equal([zzzBatch.Id, planetBatch.Id], jobs.Select(job => Assert.Single(job.Codes).AppearanceId));

        var nextDay = AdvanceDay();
        Assert.True(store.ApplySnapshot(PetitPlanet.Id, nextDay, 1, Snapshot(planetCode with { SourceDateAdded = "12-06" })));
        Assert.True(store.RecordCheckFailure(PetitPlanet.Id, AdvanceDay(), 1, clock.Now.AddHours(1), "Damaged HTML"));

        Assert.Equal("12-06", Assert.Single(store.GetCatalog(PetitPlanet.Id).ActiveCodes).SourceDateAdded);
        Assert.Equal(planetBatch.Id, store.GetLatestBatch(PetitPlanet.Id)?.Id);
        Assert.Null(Assert.Single(store.GetCatalog(Pair).ActiveCodes).SourceDateAdded);
        Assert.Equal(zzzBatch.Id, store.GetLatestBatch(Pair)?.Id);
        Assert.Equal(CheckResult.Succeeded, store.GetLatestCheck(Pair)?.Result);
        Assert.Equal(jobs.Select(job => job.Id), store.GetDueImmediateDeliveries(10).Select(job => job.Id));
    }

    [Fact]
    public void WelcomeUsesCurrentPairAndAnExistingSubscriptionDoesNotRequeueIt()
    {
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("OLD"), ExpiredStream())));
        Assert.True(store.ApplySnapshot(OtherPair, FirstDay, 1, Snapshot(Code("OTHER"))));
        var nextDay = AdvanceDay();
        Assert.True(store.ApplySnapshot(Pair, nextDay, 1, Snapshot(Code("OLD"), Code("NEW"), ExpiredStream())));

        var signup = store.Subscribe(Chat, Pair);
        Assert.Equal(SubscriptionCatalogStatus.HasActiveCodes, signup.CatalogStatus);
        var welcome = Assert.Single(store.GetDueImmediateDeliveries(10));
        Assert.Equal(signup.Subscription, welcome.Subscription);
        Assert.Equal(DeliveryKind.Welcome, welcome.Kind);
        Assert.Null(welcome.BatchId);
        Assert.Equal(["OLD", "NEW"], welcome.Codes.Select(code => code.Key));
        Assert.NotEqual(welcome.Codes[0].AppearanceId, welcome.Codes[1].AppearanceId);

        var repeat = store.Subscribe(Chat, Pair);
        Assert.False(repeat.Created);
        Assert.Equal(signup.Subscription, repeat.Subscription);
        Assert.False(store.Unsubscribe(Chat, OtherPair, signup.Subscription.Id));
        Assert.True(store.Unsubscribe(Chat, Pair, signup.Subscription.Id));
        Assert.Empty(store.GetDueImmediateDeliveries(10));

        var again = store.Subscribe(Chat, Pair);
        Assert.True(again.Created);
        Assert.NotEqual(signup.Subscription.Id, again.Subscription.Id);
        Assert.False(store.Unsubscribe(Chat, Pair, signup.Subscription.Id));
        Assert.Equal(["OLD", "NEW"], Assert.Single(store.GetDueImmediateDeliveries(10)).Codes.Select(code => code.Key));
    }

    [Fact]
    public void SuccessfulEmptySnapshotDiffersFromNoSnapshot()
    {
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot()));

        var signup = store.Subscribe(Chat, Pair);

        Assert.Equal(SubscriptionCatalogStatus.NoActiveCodes, signup.CatalogStatus);
        Assert.NotNull(store.GetCatalog(Pair).LastSuccessfulAt);
        Assert.Null(store.GetLatestBatch(Pair));
        Assert.Empty(store.GetDueImmediateDeliveries(10));
    }

    [Fact]
    public void LegacyRewardUrlsAreIgnoredAndNotWrittenInNewSnapshots()
    {
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("ALPHA"))));
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE promo_codes SET rewards = $rewards WHERE game_id = $pair AND code_key = 'ALPHA';
            """;
        command.Parameters.AddWithValue("$pair", Pair);
        command.Parameters.AddWithValue("$rewards", """
            [{"Name":"Polychrome","Quantity":120,"Url":"https://game8.co/item","ImageUrl":"https://example.test/reward.png"}]
            """);
        Assert.Equal(1, command.ExecuteNonQuery());

        var reward = Assert.Single(Assert.Single(store.GetCatalog(Pair).ActiveCodes).Rewards);
        Assert.Equal("Polychrome ×120", reward.DisplayText);
        Assert.Equal(new Uri("https://example.test/reward.png"), reward.ImageUrl);

        Assert.True(store.ApplySnapshot(Pair, AdvanceDay(), 1, Snapshot(Code("ALPHA"))));
        command.CommandText = "SELECT rewards FROM promo_codes WHERE game_id = $pair AND code_key = 'ALPHA';";
        var stored = Assert.IsType<string>(command.ExecuteScalar());
        Assert.DoesNotContain("\"Url\"", stored);
        Assert.Contains("\"ImageUrl\"", stored);
    }

    [Fact]
    public void MetadataUpdatesAndReappearanceOfAnArchivedCodeKeepTheLatestBatch()
    {
        store.Subscribe(Chat, Pair);
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("ALPHA"), Code("BETA"))));
        var first = store.GetLatestBatch(Pair)!;

        var secondDay = AdvanceDay();
        Assert.True(store.ApplySnapshot(Pair, secondDay, 1, Snapshot(Code("ALPHA"), Code("BETA"))));
        Assert.Single(store.GetDueImmediateDeliveries(10));

        Assert.True(store.ApplySnapshot(Pair, AdvanceDay(), 1, Snapshot(Code("alpha", 300, "(Asia Server)")) with { ArchivedKeys = ["BETA"] }));
        var filtered = store.GetLatestBatch(Pair)!;
        Assert.Equal(first.Id, filtered.Id);
        Assert.Equal(first.DetectedAt, filtered.DetectedAt);
        var code = Assert.Single(filtered.ActiveCodes);
        Assert.Equal("ALPHA", code.Code);
        Assert.Equal("ALPHA", code.Key);
        Assert.Equal("(Asia Server)", code.Region);
        var reward = Assert.Single(code.Rewards);
        Assert.Equal(300, reward.Quantity);
        Assert.Equal(new Uri("https://example.test/reward.png"), reward.ImageUrl);
        Assert.Single(store.GetDueImmediateDeliveries(10));

        var fourthDay = AdvanceDay();
        Assert.True(store.ApplySnapshot(Pair, fourthDay, 1, Snapshot(Code("alpha"), Code("beta"))));
        Assert.False(store.ApplySnapshot(Pair, fourthDay, 2, Snapshot(Code("OTHER"))));
        Assert.False(store.ApplySnapshot(Pair, secondDay, 2, Snapshot(Code("OTHER"))));
        var current = store.GetLatestBatch(Pair)!;
        Assert.Equal(first.Id, current.Id);
        Assert.Equal("ALPHA", Assert.Single(current.ActiveCodes).Key);
        Assert.Equal(first.DetectedAt, current.DetectedAt);
        Assert.Contains(new DeliveryCode("BETA", first.Id), Assert.Single(store.GetDueImmediateDeliveries(10)).Codes);
        Assert.Equal(1L, ReadScalar("SELECT declared_expired FROM promo_codes WHERE code_key = 'BETA';"));
    }

    [Fact]
    public void StreamExpiryTakesEffectBetweenChecksAndIsPermanent()
    {
        store.Subscribe(Chat, Pair);
        var expiry = clock.Now.AddHours(1).ToOffset(TimeSpan.FromHours(8));
        var stream = Code("STREAM") with { Sections = PromoCodeSection.Livestream, ExpiresAt = expiry, Note = "UTC+8" };
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(stream)));
        var initialBatch = store.GetLatestBatch(Pair)!;
        Assert.Single(initialBatch.ActiveCodes);

        clock.Now = expiry.ToUniversalTime();
        Assert.Empty(store.GetCatalog(Pair).ActiveCodes);
        Assert.Equal(480L, ReadScalar("SELECT expires_offset_minutes FROM promo_codes WHERE code_key = 'STREAM';"));
        Assert.Equal("UTC+8", ReadScalar("SELECT note FROM promo_codes WHERE code_key = 'STREAM';"));
        Assert.Equal(initialBatch.Id, store.GetLatestBatch(Pair)?.Id);
        Assert.Empty(store.GetLatestBatch(Pair)!.ActiveCodes);
        Assert.Equal(SubscriptionCatalogStatus.NoActiveCodes, store.Subscribe(OtherChat, Pair).CatalogStatus);
        Assert.Single(store.GetDueImmediateDeliveries(10));

        Assert.True(store.ApplySnapshot(Pair, AdvanceDay(), 1, Snapshot(stream with { ExpiresAt = expiry.AddDays(2) })));
        Assert.Equal(initialBatch.Id, store.GetLatestBatch(Pair)?.Id);
        Assert.Empty(store.GetLatestBatch(Pair)!.ActiveCodes);
        Assert.Single(store.GetDueImmediateDeliveries(10));
        Assert.Equal(expiry.UtcTicks, ReadScalar("SELECT expires_utc FROM promo_codes WHERE declared_expired = 1 AND code_key = 'STREAM';"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FallbackCannotReactivateAnExpiredCodeEvenWithANewDeadline(bool hasDeadline)
    {
        store.Subscribe(Chat, Pair);
        var old = Code("RETURNING") with { ExpiresAt = clock.Now.AddHours(1) };
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(old)));
        var oldBatch = store.GetLatestBatch(Pair)!.Id;
        var nextDay = AdvanceDay();
        var renewed = old with { ExpiresAt = hasDeadline ? clock.Now.AddDays(4) : null };
        Assert.True(store.ApplySnapshot(Pair, nextDay, 3, Snapshot(renewed)));
        Assert.True(store.ApplySnapshot(Pair, AdvanceDay(), 3, Snapshot(renewed)));
        Assert.Empty(store.GetCatalog(Pair).ActiveCodes);
        Assert.Equal(oldBatch, store.GetLatestBatch(Pair)!.Id);
        Assert.Single(store.GetDueImmediateDeliveries(10));
    }

    [Fact]
    public void ExplicitArchivePreventsReintroductionAcrossSites()
    {
        var old = new[] { "PREVIOUS1", "PREVIOUS2", "PREVIOUS3", "PREVIOUS4" };
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(old.Select(key => Code(key)).ToArray())));
        Assert.True(store.ApplySnapshot(Pair, AdvanceDay(), 1, Snapshot(Code("CURRENT")) with { ArchivedKeys = old }));
        store.Subscribe(Chat, Pair);

        var reopened = new PromoCodeStore(new SqliteDatabase(path, DatabaseKey), clock, Moscow);
        var fallback = old.Select(key => Code(key.ToLowerInvariant())).Append(Code("FRESH")).ToArray();
        Assert.True(reopened.ApplySnapshot(Pair, AdvanceDay(), 3, Snapshot(fallback)));

        Assert.Equal(["FRESH", "CURRENT"], reopened.GetCatalog(Pair).ActiveCodes.Select(code => code.Key));
        Assert.Equal("FRESH", Assert.Single(reopened.GetLatestBatch(Pair)!.ActiveCodes).Key);
        var job = Assert.Single(reopened.GetDueImmediateDeliveries(10), job => job.Kind == DeliveryKind.NewCodes);
        Assert.Equal("FRESH", Assert.Single(job.Codes).Key);
        Assert.Equal(4L, ReadScalar("SELECT count(*) FROM promo_codes WHERE code_key LIKE 'PREVIOUS%' AND declared_expired = 1 AND appearance_batch_id IS NULL;"));
    }

    [Fact]
    public void LostDeadlineCannotMakeAnExpiredPetitPlanetCodeNewAgain()
    {
        database.Initialize(Moscow, PetitPlanet);
        var code = Code("TIMEDCODE");
        var expiry = clock.Now.AddHours(1);
        Assert.True(store.ApplySnapshot(PetitPlanet.Id, FirstDay, 1, Snapshot(code with { ExpiresAt = expiry })));
        Assert.True(store.ApplySnapshot(PetitPlanet.Id, AdvanceDay(), 1, Snapshot()));
        store.Subscribe(Chat, PetitPlanet.Id);
        Assert.True(store.ApplySnapshot(PetitPlanet.Id, AdvanceDay(), 3, Snapshot(code)));
        Assert.Empty(store.GetCatalog(PetitPlanet.Id).ActiveCodes);
        Assert.Empty(store.GetNewCodes(PetitPlanet.Id).Batch!.ActiveCodes);
        Assert.Empty(store.GetDueImmediateDeliveries(10));
        Assert.Equal(expiry.UtcTicks, ReadScalar("SELECT expires_utc FROM promo_codes WHERE code_key = 'TIMEDCODE';"));
    }

    [Fact]
    public void FallbackExpiresOnlyExplicitlyArchivedOrOutdatedCodesAndRetainsKnownDeadlines()
    {
        var deadline = clock.Now.AddDays(3);
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(
            Code("ARCHIVED"), Code("PAST"), Code("DATED"), Code("UNCHANGED"))));
        var first = store.GetLatestBatch(Pair)!.Id;
        var fallback = Snapshot(Code("PAST") with { ExpiresAt = clock.Now },
            Code("DATED") with { ExpiresAt = deadline }) with { ArchivedKeys = ["archived"] };
        Assert.True(store.ApplySnapshot(Pair, AdvanceDay(), 3, fallback));
        Assert.Equal(["DATED", "UNCHANGED"], store.GetCatalog(Pair).ActiveCodes.Select(code => code.Key));

        Assert.True(store.ApplySnapshot(Pair, AdvanceDay(), 1, Snapshot(
            Code("ARCHIVED"), Code("PAST"), Code("DATED"), Code("UNCHANGED"))));
        Assert.Equal(deadline, store.GetCatalog(Pair).ActiveCodes[0].ExpiresAt);
        clock.Now = deadline;
        Assert.Equal("UNCHANGED", Assert.Single(store.GetCatalog(Pair).ActiveCodes).Key);
        Assert.Equal(first, store.GetLatestBatch(Pair)!.Id);
    }

    [Fact]
    public void DecemberArchivesProtectNewAndExistingCatalogsBeforeAnyGame8Request()
    {
        var genshin = PromoGame.GenshinImpact;
        var starRail = PromoGame.HonkaiStarRail;
        database.Initialize(Moscow, Game8, PetitPlanet, genshin, starRail);
        Assert.Equal(531L, ReadScalar("SELECT count(*) FROM promo_codes WHERE declared_expired = 1;"));
        Assert.Null(store.GetLatestBatch(Pair));

        // Имитируем базу схемы 12 до импорта архива, в которую резерв уже вернул старый код.
        ReadScalar("DELETE FROM promo_codes WHERE code_key = 'POMPOMPOWER';");
        Assert.True(store.ApplySnapshot(starRail.Id, FirstDay, 3, Snapshot(Code("POMPOMPOWER"))));
        database.Initialize(Moscow, Game8, PetitPlanet, genshin, starRail);
        Assert.Empty(store.GetLatestBatch(starRail.Id)!.ActiveCodes);

        var day = AdvanceDay();
        foreach (var (pair, count, key) in new[] { (Game8, 80, "ZZZ25ROWBY"), (PetitPlanet, 1, "8BPTGJZNWM8Z"),
                     (genshin, 215, "genshin0928a"), (starRail, 235, "POMPOMPOWER") })
        {
            Assert.Equal((long)count, ReadScalar($"SELECT count(*) FROM promo_codes WHERE game_id = '{pair.Id}' AND declared_expired = 1;"));
            store.Subscribe(Chat, pair.Id);
            Assert.True(store.ApplySnapshot(pair.Id, day, 3, Snapshot(Code(key), Code("FRESH"))));
            Assert.Equal("FRESH", Assert.Single(store.GetCatalog(pair.Id).ActiveCodes).Key);
        }
        var jobs = store.GetDueImmediateDeliveries(10);
        Assert.Equal(4, jobs.Count);
        Assert.All(jobs, job => Assert.Equal("FRESH", Assert.Single(job.Codes).Key));
    }

    [Fact]
    public void MigrationFromVersionElevenRecoversHistoryAndFiltersSavedDelivery()
    {
        database.Initialize(Moscow, Game8, PetitPlanet, OtherGame);
        ReadScalar("DELETE FROM promo_codes WHERE declared_expired = 1;");
        store.Subscribe(Chat, Pair);
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 3,
            Snapshot(Code("HOLLOWRUN33"), Code("REMOVED"), Code("LIVE"))));
        Assert.True(store.ApplySnapshot(PetitPlanet.Id, FirstDay, 3,
            Snapshot(Code("8BPTGJZNWM8Z"), Code("INKSHIFT33"))));
        store.PlanDelivery(store.GetDueImmediateDeliveries(1), (kind, items) => TelegramCards.Plan(Game8, kind, items));
        var plan = Assert.IsType<DeliverySlot>(store.GetNextDeliveryPlan());
        Assert.Contains("HOLLOWRUN33", store.GetDeliveryPart(plan.Id)!.Html);
        RestoreVersionTwelve();
        ReadScalar("""
            DELETE FROM promo_codes WHERE code_key = 'REMOVED';
            DROP INDEX current_promo_codes;
            DROP INDEX promo_code_batches;
            PRAGMA user_version = 11;
            """);

        var upgraded = new SqliteDatabase(path, DatabaseKey);
        upgraded.Initialize(Moscow, Game8, PetitPlanet, OtherGame);
        upgraded.Initialize(Moscow, Game8, PetitPlanet, OtherGame);
        var reopened = new PromoCodeStore(upgraded, clock, Moscow);
        Assert.Equal(13L, ReadScalar("PRAGMA user_version;"));
        Assert.Null(ReadScalar("PRAGMA foreign_key_check;"));
        Assert.Equal("LIVE", Assert.Single(reopened.GetCatalog(Pair).ActiveCodes).Key);
        Assert.Equal("INKSHIFT33", Assert.Single(reopened.GetCatalog(PetitPlanet.Id).ActiveCodes).Key);
        var html = reopened.GetDeliveryPart(plan.Id)!.Html;
        Assert.Contains("code=LIVE", html);
        Assert.DoesNotContain("REMOVED", html);
        Assert.DoesNotContain("HOLLOWRUN33", html);
        var stale = Snapshot(Code("REMOVED"), Code("HOLLOWRUN33"), Code("INKSHIFT33"), Code("LEVELUP33"), Code("RETURN2ZZZ"));
        Assert.True(reopened.ApplySnapshot(Pair, AdvanceDay(), 3, stale));
        Assert.Equal("LIVE", Assert.Single(reopened.GetLatestBatch(Pair)!.ActiveCodes).Key);
        Assert.Empty(reopened.GetDueImmediateDeliveries(10));
        Assert.Equal(82L, ReadScalar("SELECT count(*) FROM promo_codes WHERE declared_expired = 1;"));
    }

    [Fact]
    public void ArchiveDoesNotConsumeTheFallbackBudgetOrKeepOldDeliveryBatches()
    {
        var keys = Enumerable.Range(1, 600).Select(index => $"RETIRED{index}").ToArray();
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("FIRST")) with { ArchivedKeys = keys }));
        Assert.True(store.ApplySnapshot(Pair, AdvanceDay(), 1, Snapshot(Code("SECOND")) with { ArchivedKeys = ["FIRST"] }));
        Assert.Equal(1L, ReadScalar("SELECT count(*) FROM batches;"));
        Assert.True(store.ApplySnapshot(Pair, AdvanceDay(), 3,
            Snapshot(Code("FIRST"), Code("retired555"), Code("THIRD"))));
        Assert.Equal(["THIRD", "SECOND"], store.GetCatalog(Pair).ActiveCodes.Select(code => code.Key));
        Assert.Equal(681L, ReadScalar("SELECT count(*) FROM promo_codes WHERE declared_expired = 1;"));
        Assert.Equal("THIRD", Assert.Single(store.GetLatestBatch(Pair)!.ActiveCodes).Key);
    }

    [Fact]
    public void FallbackMergeRejectsAccumulatedCatalogWithoutChangingTheQueue()
    {
        store.Subscribe(Chat, Pair);
        var first = Enumerable.Range(1, 250).Select(index => Code($"CODE{index}")).ToArray();
        var second = Enumerable.Range(251, 250).Select(index => Code($"CODE{index}")).ToArray();
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(first)));
        Assert.True(store.ApplySnapshot(Pair, AdvanceDay(), 1, Snapshot(second)));
        var before = store.GetLatestCheck(Pair);
        var batch = store.GetLatestBatch(Pair)!.Id;
        Assert.Throws<InvalidDataException>(() =>
            store.ApplySnapshot(Pair, AdvanceDay(), 1, Snapshot(Code("EXTRA"))));
        Assert.Equal(500, store.GetCatalog(Pair).ActiveCodes.Count);
        Assert.Equal(before, store.GetLatestCheck(Pair));
        Assert.Equal(batch, store.GetLatestBatch(Pair)!.Id);
        Assert.Equal(2, store.GetDueImmediateDeliveries(10).Count);
    }

    [Fact]
    public void FailurePreservesSnapshotAndTheNextAttemptAcrossDatabaseInitialization()
    {
        store.Subscribe(Chat, Pair);
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("ALPHA"))));
        var lastSuccessfulAt = store.GetCatalog(Pair).LastSuccessfulAt;
        var batch = store.GetLatestBatch(Pair)!;
        var job = Assert.Single(store.GetDueImmediateDeliveries(10));
        var nextDay = AdvanceDay();
        var retryAt = clock.Now.AddHours(1);
        Assert.True(store.RecordCheckFailure(Pair, nextDay, 1, retryAt, "Game8 returned HTTP 202."));
        Assert.False(store.RecordCheckFailure(Pair, nextDay, 1, retryAt.AddHours(1), "Stale failure"));
        RestoreVersionTwelve();
        ReadScalar("""
            ALTER TABLE checks DROP COLUMN fallback_retry_after_utc;
            PRAGMA user_version = 10;
            """);

        var reopenedDatabase = new SqliteDatabase(path, DatabaseKey);
        reopenedDatabase.Initialize(Moscow, Game8, OtherGame);
        var reopened = new PromoCodeStore(reopenedDatabase, clock, Moscow);

        Assert.Equal(13L, ReadScalar("PRAGMA user_version;"));
        Assert.Null(ReadScalar("PRAGMA foreign_key_check;"));
        Assert.Equal(lastSuccessfulAt, reopened.GetCatalog(Pair).LastSuccessfulAt);
        Assert.Equal(batch.Id, reopened.GetLatestBatch(Pair)?.Id);
        Assert.Equal(job.Id, Assert.Single(reopened.GetDueImmediateDeliveries(10)).Id);
        Assert.Equal(new CheckCycle(nextDay, 1, clock.Now, retryAt, CheckResult.Retry, "Game8 returned HTTP 202."),
            reopened.GetLatestCheck(Pair));

        clock.Now = retryAt;
        Assert.True(reopened.ApplySnapshot(Pair, nextDay, 2, Snapshot(Code("ALPHA"))));
        Assert.Equal(new CheckCycle(nextDay, 2, retryAt, null, CheckResult.Succeeded, null), reopened.GetLatestCheck(Pair));
        Assert.Equal(retryAt, reopened.GetCatalog(Pair).LastSuccessfulAt);
        Assert.Single(reopened.GetDueImmediateDeliveries(10));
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
            return store.Subscribe(Chat, Pair);
        }, TestContext.Current.CancellationToken);
        var refresh = Task.Run(async () =>
        {
            await start.Task;
            return store.ApplySnapshot(Pair, nextDay, 1, Snapshot(Code("OLD"), Code("NEW")));
        }, TestContext.Current.CancellationToken);

        start.SetResult();

        Assert.True((await subscribe).Created);
        Assert.True(await refresh);
        var deliveries = store.GetDueImmediateDeliveries(10);
        Assert.All(deliveries, delivery => Assert.Equal(Chat, delivery.Subscription.ChatId));
        Assert.Equal(["NEW", "OLD"], deliveries.SelectMany(job => job.Codes).Select(code => code.Key).Order());
        Assert.Contains("OLD", Assert.Single(deliveries, job => job.Kind == DeliveryKind.Welcome).Codes.Select(code => code.Key));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SignupAndRefreshQueueEachCodeExactlyOnceInEitherOrder(bool subscribeFirst)
    {
        Assert.True(store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("OLD"))));
        var nextDay = AdvanceDay();
        if (subscribeFirst)
        {
            Assert.True(store.Subscribe(Chat, Pair).Created);
        }

        Assert.True(store.ApplySnapshot(Pair, nextDay, 1, Snapshot(Code("OLD"), Code("NEW"))));
        if (!subscribeFirst)
        {
            Assert.True(store.Subscribe(Chat, Pair).Created);
        }

        var jobs = store.GetDueImmediateDeliveries(10);
        var welcome = Assert.Single(jobs, job => job.Kind == DeliveryKind.Welcome);
        var newCodes = jobs.Where(job => job.Kind == DeliveryKind.NewCodes).ToArray();
        if (subscribeFirst)
        {
            Assert.Equal(2, jobs.Count);
            Assert.Equal("OLD", Assert.Single(welcome.Codes).Key);
            Assert.Equal("NEW", Assert.Single(Assert.Single(newCodes).Codes).Key);
        }
        else
        {
            Assert.Single(jobs);
            Assert.Equal(["OLD", "NEW"], welcome.Codes.Select(code => code.Key));
        }
    }

    [Fact]
    public void FailureToQueueRollsBackSnapshotAndCycleCompletion()
    {
        store.Subscribe(Chat, Pair);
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
        Assert.Equal("OLD", Assert.Single(Assert.Single(store.GetDueImmediateDeliveries(10)).Codes).Key);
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

        Assert.Throws<SqliteException>(() => store.Subscribe(Chat, Pair));

        Assert.Empty(store.GetSubscriptions(Chat));
        Assert.Empty(store.GetDueImmediateDeliveries(10));
    }

    private object? ReadScalar(string sql)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private void RestoreVersionTwelve()
    {
        ReadScalar("""
            ALTER TABLE checks ADD COLUMN retry_after_utc INTEGER;
            ALTER TABLE checks ADD COLUMN fallback_retry_after_utc INTEGER;
            ALTER TABLE subscriptions ADD COLUMN format TEXT NOT NULL DEFAULT 'text';
            DROP TABLE source_checks;
            ALTER TABLE promo_codes DROP COLUMN sources;
            ALTER TABLE games RENAME TO pairs;
            ALTER TABLE pairs ADD COLUMN source_id TEXT NOT NULL DEFAULT 'game8';
            UPDATE pairs SET source_id = 'source2' WHERE id = 'zzz-source2';
            ALTER TABLE promo_codes RENAME COLUMN game_id TO pair_id;
            ALTER TABLE subscriptions RENAME COLUMN game_id TO pair_id;
            ALTER TABLE batches RENAME COLUMN game_id TO pair_id;
            ALTER TABLE checks RENAME COLUMN game_id TO pair_id;
            ALTER TABLE delivery_queue RENAME COLUMN game_id TO pair_id;
            PRAGMA user_version = 12;
            """);
    }

    private void RestoreVersionSevenCatalog(params string[] sources)
    {
        RestoreVersionTwelve();
        ReadScalar("CREATE UNIQUE INDEX pair_source ON pairs (id, source_id);");
        foreach (var source in sources)
        {
            ReadScalar(
                $"""
                CREATE TABLE codes_{source} (
                    pair_id TEXT NOT NULL,
                    source_id TEXT NOT NULL DEFAULT '{source}' CHECK (source_id = '{source}'),
                    code_key TEXT COLLATE NOCASE NOT NULL,
                    code TEXT NOT NULL,
                    region TEXT,
                    rewards TEXT NOT NULL CHECK (json_array_length(rewards) > 0),
                    sections INTEGER NOT NULL CHECK (sections IN (1, 2, 3)),
                    note TEXT,
                    declared_expired INTEGER NOT NULL CHECK (declared_expired IN (0, 1)),
                    expires_utc INTEGER,
                    expires_offset_minutes INTEGER,
                    appearance_batch_id INTEGER,
                    position INTEGER NOT NULL CHECK (position >= 0),
                    game8_date_added TEXT,
                    CHECK ((expires_utc IS NULL) = (expires_offset_minutes IS NULL)),
                    PRIMARY KEY (pair_id, code_key),
                    FOREIGN KEY (pair_id, source_id) REFERENCES pairs (id, source_id),
                    FOREIGN KEY (pair_id, appearance_batch_id) REFERENCES batches (pair_id, id)
                );
                INSERT INTO codes_{source} (pair_id, code_key, code, region, rewards, sections, note, declared_expired,
                                            expires_utc, expires_offset_minutes, appearance_batch_id, position, game8_date_added)
                SELECT c.pair_id, c.code_key, c.code, c.region, c.rewards, c.sections, c.note, c.declared_expired,
                       c.expires_utc, c.expires_offset_minutes, c.appearance_batch_id, c.position, c.source_date_added
                FROM promo_codes c JOIN pairs p ON p.id = c.pair_id WHERE p.source_id = '{source}' AND c.rewards <> '[]';
                """);
        }

        ReadScalar("""
            DROP TRIGGER release_delivery_payload;
            DROP INDEX delivery_payload_refs;
            ALTER TABLE delivery_plans ADD COLUMN payload TEXT NOT NULL DEFAULT '[]';
            UPDATE delivery_plans SET payload = (SELECT body FROM delivery_payloads WHERE id = delivery_plans.payload_id);
            ALTER TABLE delivery_plans DROP COLUMN payload_id;
            DROP TABLE delivery_payloads;
            DROP TABLE promo_codes;
            ALTER TABLE checks DROP COLUMN retry_after_utc;
            ALTER TABLE checks DROP COLUMN fallback_retry_after_utc;
            PRAGMA user_version = 7;
            """);
    }

    private void RestoreVersionTwoQueueSchema()
    {
        RestoreVersionSevenCatalog("game8");
        ReadScalar(
            """
            DROP TABLE delivery_plan_jobs;
            DROP TABLE delivery_plans;
            DROP TABLE delivery_chat_state;
            DROP TABLE schedule_settings;
            ALTER TABLE codes_game8 DROP COLUMN game8_date_added;
            CREATE TABLE notification_preferences (chat_id INTEGER PRIMARY KEY, local_time_ticks INTEGER NOT NULL);
            INSERT INTO notification_preferences SELECT chat_id, local_hour * 36000000000 FROM notification_hours;
            DROP TABLE notification_hours;
            DROP INDEX delivery_hourly_due;
            DROP INDEX delivery_immediate_due;
            ALTER TABLE delivery_queue ADD COLUMN next_attempt_utc INTEGER NOT NULL DEFAULT 0;
            UPDATE delivery_queue SET next_attempt_utc = COALESCE(retry_after_utc, available_utc);
            ALTER TABLE delivery_queue DROP COLUMN hourly;
            ALTER TABLE delivery_queue DROP COLUMN retry_after_utc;
            CREATE INDEX delivery_due ON delivery_queue (state, next_attempt_utc, id);
            PRAGMA user_version = 2;
            """);
    }

    private DateOnly AdvanceDay()
    {
        clock.Now = clock.Now.AddDays(1);
        return DateOnly.FromDateTime(clock.Now.UtcDateTime);
    }

    private static PromoCodeSnapshot Snapshot(params PromoCode[] codes) => new(codes, "Alternative codes");

    private static PromoCode Code(string value, int quantity = 120, string? region = null) =>
        new(value, value.ToUpperInvariant(), region,
            [new PromoCodeReward("Polychrome", quantity, new Uri("https://example.test/reward.png"))],
            PromoCodeSection.Active, Note: null, ExpiresAt: null, DeclaredExpired: false);

    private static PromoCode ExpiredStream() =>
        Code("EXPIRED") with { Sections = PromoCodeSection.Livestream, DeclaredExpired = true };

    public void Dispose()
    {
        using var connection = database.CreateConnection();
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


    [Theory]
    [InlineData(1000)]
    [InlineData(10000)]
    [InlineData(100000)]
    public void LargeReadyQueueUsesIndex(int count)
    {
        ReadScalar($"""
            WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i < {count})
            INSERT INTO subscriptions (chat_id, game_id) SELECT i, 'zzz' FROM n;
            INSERT INTO delivery_payloads(id, body) VALUES(1, '[]');
            INSERT INTO delivery_plans(subscription_id, payload_id, next_attempt_utc) SELECT id, 1, 1 FROM subscriptions;
            """);
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var plan = transaction.Command("EXPLAIN QUERY PLAN " + PromoCodeStore.ReadyPlanSql, ("$now", clock.Now.UtcTicks));
        using var reader = plan.ExecuteReader();
        var details = new List<string>();
        while (reader.Read())
        {
            details.Add(reader.GetString(3));
        }
        reader.Close();
        Assert.Contains(details, line => line.Contains("delivery_plan_due"));
        Assert.DoesNotContain(details, line => line.Contains("TEMP B-TREE"));
        Assert.Equal(1, store.GetNextDeliveryPlan()?.Id);
    }

    [Fact]
    public void ReschedulingDuringRenderInvalidatesThePreparedPlan()
    {
        store.Subscribe(Chat, Pair);
        store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("ALPHA")));
        store.PlanDelivery(store.GetDueImmediateDeliveries(1), (_, _) =>
        {
            Assert.True(store.SetNotificationHour(Chat, 18));
            return new DeliveryDraft("obsolete", []);
        });

        Assert.Null(store.GetNextDeliveryPlan());
        Assert.Single(store.GetDueHourlyDeliveries(clock.Now.AddDays(1)));
    }

    [Fact]
    public void SharedPayloadSurvivesUntilLastSubscriptionIsDeleted()
    {
        store.Subscribe(Chat, Pair);
        store.Subscribe(OtherChat, Pair);
        store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("ALPHA")));
        foreach (var job in store.GetDueImmediateDeliveries(2))
        {
            store.PlanDelivery([job], (_, items) => new DeliveryDraft("Heading",
                [[new DeliveryFragment(Assert.Single(items).Identity, "text")]]));
        }

        Assert.Equal(1L, ReadScalar("SELECT count(*) FROM delivery_payloads;"));
        store.DeleteChatData(Chat);
        Assert.Equal(1L, ReadScalar("SELECT count(*) FROM delivery_payloads;"));
        store.DeleteChatData(OtherChat);
        Assert.Equal(0L, ReadScalar("SELECT count(*) FROM delivery_payloads;"));
    }

    [Fact]
    public void HourlyPagesKeepAllBatchesForEachSubscription()
    {
        ReadScalar("""
            WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i < 130)
            INSERT INTO subscriptions (chat_id, game_id) SELECT i, 'zzz' FROM n;
            INSERT INTO notification_hours SELECT chat_id, 4 FROM subscriptions;
            """);
        store.ApplySnapshot(Pair, FirstDay, 1, Snapshot(Code("ALPHA")));
        store.ApplySnapshot(Pair, AdvanceDay(), 1, Snapshot(Code("BETA")));
        var groups = store.EnumerateHourlyDeliveries(clock.Now.AddDays(1)).ToArray();
        Assert.Equal(130, groups.Select(group => group.Subscription.Id).Distinct().Count());
        Assert.Equal(130, groups.Length);
        Assert.All(groups, group => Assert.Equal(2, group.Deliveries.Count));
    }
}
