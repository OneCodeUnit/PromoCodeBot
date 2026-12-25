using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using PromoCodeBot.Catalog;
using PromoCodeBot.Game8;
using PromoCodeBot.Scheduling;
using PromoCodeBot.Storage;

namespace PromoCodeBot.Tests;

public sealed class ScheduledPromoCodeCheckTests : IDisposable
{
    private const string DatabaseKey = "promocodebot-schedule-test-key";
    private static readonly PromoGame Pair = PromoGame.ZenlessZoneZero;
    private static readonly PromoGame PetitPlanet = PromoGame.PetitPlanet;
    private static readonly TimeZoneInfo Moscow = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");
    private static readonly DailyCheckSchedule Schedule = new(new TimeOnly(9, 0), Moscow, (_, _) => TimeSpan.Zero);
    private readonly string path = Path.Combine(Path.GetTempPath(), $"promocodebot-schedule-{Guid.NewGuid():N}", "bot.db");
    private readonly TestClock clock = new(Utc(7, 5));
    private readonly PromoCodeStore store;

    public ScheduledPromoCodeCheckTests() => store = OpenStore();

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task SitesStartTogetherAndOnlyTotalFailureRetries(bool first, bool second)
    {
        var token = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        async Task<PromoCodeSnapshot> Read(bool success)
        {
            if (++started == 2) gate.SetResult();
            await gate.Task.WaitAsync(token);
            if (!success) throw new TaskCanceledException();
            return new([new PromoCode("SAME", "SAME", null, [new("Mora", 5, null)], PromoCodeSection.Active,
                null, null, false)], null);
        }

        var check = new ScheduledPromoCodeCheck([new Site("game8", () => Read(first)), new Site("prydwen", () => Read(second))],
            store, Schedule, clock, NullLogger<ScheduledPromoCodeCheck>.Instance);
        var pending = check.RunIfDueAsync(Pair, token);
        Assert.Equal(2, started);
        await pending;
        Assert.Equal(first || second ? CheckResult.Succeeded : CheckResult.Retry, store.GetLatestCheck(Pair.Id)?.Result);
        if (first || second)
        {
            var code = Assert.Single(store.GetCatalog(Pair.Id).ActiveCodes);
            Assert.Equal(first && second ? 2 : 1, code.Sources.Length);
        }
    }

    [Fact]
    public async Task AlternativeNoteSurvivesGame8FailureAndClearsAfterSuccessfulRemoval()
    {
        const string note = "Use alternative codes.";
        var token = TestContext.Current.CancellationToken;
        var game8 = new Site("game8", () => clock.Now.Day switch
        {
            7 => Task.FromResult(new PromoCodeSnapshot([], note)),
            8 => throw new HttpRequestException("503"),
            _ => Task.FromResult(new PromoCodeSnapshot([], null))
        });
        var prydwen = new Site("prydwen", () => Task.FromResult(new PromoCodeSnapshot([], null)));
        var check = new ScheduledPromoCodeCheck([game8, prydwen], store, Schedule, clock,
            NullLogger<ScheduledPromoCodeCheck>.Instance);

        clock.Now = await check.RunIfDueAsync(Pair, token);
        Assert.Equal(note, store.GetCatalog(Pair.Id).AlternativeCodesNote);
        clock.Now = await check.RunIfDueAsync(Pair, token);
        Assert.Equal(CheckResult.Succeeded, store.GetLatestCheck(Pair.Id)?.Result);
        Assert.Equal(note, OpenStore().GetCatalog(Pair.Id).AlternativeCodesNote);
        await check.RunIfDueAsync(Pair, token);
        Assert.Null(OpenStore().GetCatalog(Pair.Id).AlternativeCodesNote);
    }

    [Fact]
    public async Task MixedFailuresRetryOnlyAvailableSites()
    {
        var token = TestContext.Current.CancellationToken;
        var first = 0;
        var second = 0;
        var accepted = new Site("game8", () =>
        {
            first++;
            throw new HttpRequestException("202", null, HttpStatusCode.Accepted);
        });
        var unavailable = new Site("prydwen", () =>
        {
            second++;
            throw new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable);
        });
        var check = new ScheduledPromoCodeCheck([accepted, unavailable], store, Schedule, clock,
            NullLogger<ScheduledPromoCodeCheck>.Instance);
        clock.Now = await check.RunIfDueAsync(Pair, token);
        clock.Now = await check.RunIfDueAsync(Pair, token);
        await check.RunIfDueAsync(Pair, token);
        Assert.Equal(2, first);
        Assert.Equal(3, second);
        Assert.Equal(CheckResult.Retry, store.GetLatestCheck(Pair.Id)?.Result);
    }

    private sealed class Site(string id, Func<Task<PromoCodeSnapshot>> read) : IPromoCodeSource
    {
        public string SourceId => id;
        public Task<PromoCodeSnapshot> ReadSnapshotAsync(PromoGame game, CancellationToken token) => read();
    }

    [Theory]
    [InlineData("game8")]
    [InlineData("prydwen")]
    public async Task ServerDelaySurvivesPartialSuccessAndDoesNotBlockOtherSite(string limited)
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new RoutingHandler(uri =>
        {
            var response = Reply(HttpStatusCode.Accepted, "");
            response.Headers.Add("Retry-After", "172800");
            response.Headers.Add("x-amzn-waf-action", "challenge");
            return response;
        });
        using var client = new HttpClient(handler);
        IPromoCodeSource source = limited == "game8" ? new Game8Source(new Game8PageClient(client), new Game8PageParser())
            : new CardSource(new Game8PageClient(client), limited);
        var other = new Site(limited == "game8" ? "prydwen" : "game8", () => Task.FromResult(new PromoCodeSnapshot([], null)));
        for (var day = 7; day <= 8; day++)
        {
            clock.Now = Utc(day, 9);
            var check = new ScheduledPromoCodeCheck([source, other], OpenStore(), Schedule, clock, NullLogger<ScheduledPromoCodeCheck>.Instance);
            await check.RunIfDueAsync(Pair, token);
            Assert.Equal(CheckResult.Succeeded, store.GetLatestCheck(Pair.Id)?.Result);
            Assert.Equal(Utc(9, 9), store.ReadDelays(Pair.Id)[limited].RetryAfter);
        }
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task HostedWorkerChecksAtTheNearestDeadlineAndStopsWhileWaiting()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var zzzHtml = await ReadFixture(timeout.Token);
        var planetHtml = await ReadFixture(timeout.Token, "petit-planet-codes.html");
        var handler = new RoutingHandler(url => Reply(HttpStatusCode.OK, url == Pair.Game8Url ? zzzHtml : planetHtml));
        using var client = new HttpClient(handler);
        var database = new SqliteDatabase(path, DatabaseKey);
        database.Initialize(Moscow, Pair, PetitPlanet);
        var timerClock = new TimerClock(clock.Now);
        var storage = new PromoCodeStore(database, timerClock, Moscow);
        var schedule = new DailyCheckSchedule(new TimeOnly(9, 0), Moscow,
            (gameId, _) => gameId == Pair.Id ? TimeSpan.Zero : TimeSpan.FromMinutes(30));
        var check = new ScheduledPromoCodeCheck([new Game8Source(new Game8PageClient(client, timerClock), new Game8PageParser())],
            storage, schedule, timerClock, NullLogger<ScheduledPromoCodeCheck>.Instance);
        using var worker = new Worker(check, [Pair, PetitPlanet], timerClock);

        await worker.StartAsync(timeout.Token);
        try
        {
            var betweenGames = await timerClock.Timers.Reader.ReadAsync(timeout.Token);
            Assert.Equal(TimeSpan.FromSeconds(1), betweenGames.DueAfter);
            Assert.Equal([Pair.Game8Url], handler.Requests);
            Assert.Null(storage.GetLatestCheck(PetitPlanet.Id));
            timerClock.Now += betweenGames.DueAfter;
            betweenGames.Fire();

            var firstWait = await timerClock.Timers.Reader.ReadAsync(timeout.Token);
            Assert.Equal(Utc(8, 6) - timerClock.Now, firstWait.DueAfter);
            Assert.Equal([Pair.Game8Url, PetitPlanet.Game8Url], handler.Requests);

            timerClock.Now = Utc(8, 6).AddMinutes(-1);
            firstWait.Fire();
            var beforeDeadline = await timerClock.Timers.Reader.ReadAsync(timeout.Token);
            Assert.Equal(TimeSpan.FromMinutes(1), beforeDeadline.DueAfter);
            Assert.Equal(2, handler.Requests.Count);

            timerClock.Now = Utc(8, 6);
            beforeDeadline.Fire();
            var secondWait = await timerClock.Timers.Reader.ReadAsync(timeout.Token);
            Assert.Equal(TimeSpan.FromMinutes(30), secondWait.DueAfter);
            Assert.Equal([Pair.Game8Url, PetitPlanet.Game8Url, Pair.Game8Url], handler.Requests);
            Assert.Equal(new DateOnly(2026, 12, 8), storage.GetLatestCheck(Pair.Id)?.Date);
            Assert.Equal(new DateOnly(2026, 12, 7), storage.GetLatestCheck(PetitPlanet.Id)?.Date);
        }
        finally
        {
            await worker.StopAsync(timeout.Token);
        }

        Assert.True(worker.ExecuteTask!.IsCanceled);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task WorkerRoutesEachPairToItsSourceAndRetriesOnlyTheFailedSource()
    {
        var otherPair = Pair with
        {
            Id = "zzz-source2",
            Pages = [new("source2", "Second source", new("https://source.example/zzz"))]
        };
        var storage = OpenStore(Pair, otherPair);
        var token = TestContext.Current.CancellationToken;
        var html = await ReadFixture(token);
        var game8 = new RoutingHandler(url => url == Pair.Game8Url
            ? Reply(HttpStatusCode.OK, html)
            : throw new InvalidOperationException($"Unexpected Game8 request to {url}."));
        using var client = new HttpClient(game8);
        var otherSource = new StubSource(otherPair.Pages[0].SourceId);
        var check = new ScheduledPromoCodeCheck([new Game8Source(new Game8PageClient(client), new Game8PageParser()), otherSource],
            storage, Schedule, clock, NullLogger<ScheduledPromoCodeCheck>.Instance);
        using var worker = new Worker(check, [Pair, otherPair], clock);

        var retryAt = await worker.RunDueChecksAsync(token);
        Assert.Equal(clock.Now.AddHours(1), retryAt);
        Assert.Equal(Pair.Game8Url, Assert.Single(game8.Requests));
        Assert.Equal(otherPair, Assert.Single(otherSource.Requests));
        Assert.Equal(CheckResult.Succeeded, storage.GetLatestCheck(Pair.Id)?.Result);
        Assert.Equal(CheckResult.Retry, storage.GetLatestCheck(otherPair.Id)?.Result);

        clock.Now = retryAt;
        Assert.Equal(Utc(8, 6), await worker.RunDueChecksAsync(token));
        Assert.Single(game8.Requests);
        Assert.Equal([otherPair, otherPair], otherSource.Requests);
        Assert.Equal(2, storage.GetLatestCheck(otherPair.Id)?.Attempt);
        var code = Assert.Single(storage.GetCatalog(otherPair.Id).ActiveCodes);
        Assert.Equal("3BRINGER1202", code.Key);
        Assert.Equal(3, Assert.Single(code.Rewards).Quantity);
        Assert.Equal(120, Assert.Single(Assert.Single(storage.GetCatalog(Pair.Id).ActiveCodes,
            item => item.Key == code.Key).Rewards).Quantity);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothGamesRunInitiallyAndOnlyTheFailedGameRetriesAfterRestart(bool petitPlanetFails)
    {
        var token = TestContext.Current.CancellationToken;
        var zzzHtml = await ReadFixture(token);
        var planetHtml = await ReadFixture(token, "petit-planet-codes.html");
        var storage = OpenStore(Pair, PetitPlanet);
        var failing = petitPlanetFails ? PetitPlanet : Pair;
        var succeeding = petitPlanetFails ? Pair : PetitPlanet;
        var fail = true;
        var handler = new RoutingHandler(url => fail && url == failing.Game8Url
            ? Reply(HttpStatusCode.OK, "<html>Damaged article</html>")
            : Reply(HttpStatusCode.OK, url == PetitPlanet.Game8Url ? planetHtml : zzzHtml));
        using var client = new HttpClient(handler);
        var schedule = ReadPersistedSchedule();
        using var worker = CreateGame8Worker(client, storage, schedule);

        var retryAt = clock.Now.AddHours(1);
        Assert.Equal(retryAt, await worker.RunDueChecksAsync(token));
        Assert.Equal([Pair.Game8Url, PetitPlanet.Game8Url], handler.Requests);
        Assert.Equal(CheckResult.Succeeded, storage.GetLatestCheck(succeeding.Id)?.Result);
        Assert.Equal(CheckResult.Retry, storage.GetLatestCheck(failing.Id)?.Result);
        Assert.NotEmpty(storage.GetCatalog(succeeding.Id).ActiveCodes);
        Assert.Empty(storage.GetCatalog(failing.Id).ActiveCodes);

        fail = false;
        var reopenedStore = OpenStore(Pair, PetitPlanet);
        var reopenedSchedule = ReadPersistedSchedule();
        using var restarted = CreateGame8Worker(client, reopenedStore, reopenedSchedule);
        clock.Now = retryAt.AddTicks(-1);
        Assert.Equal(retryAt, await restarted.RunDueChecksAsync(token));
        Assert.Equal(2, handler.Requests.Count);

        clock.Now = retryAt;
        var wakeAt = await restarted.RunDueChecksAsync(token);
        Assert.Equal([Pair.Game8Url, PetitPlanet.Game8Url, failing.Game8Url], handler.Requests);
        Assert.Equal(2, reopenedStore.GetLatestCheck(failing.Id)?.Attempt);
        Assert.Equal(CheckResult.Succeeded, reopenedStore.GetLatestCheck(failing.Id)?.Result);
        Assert.Equal(1, reopenedStore.GetLatestCheck(succeeding.Id)?.Attempt);
        Assert.NotEmpty(reopenedStore.GetCatalog(failing.Id).ActiveCodes);
        var deadlines = new[] { Pair, PetitPlanet }.Select(pair =>
            schedule.Next(pair.Id, reopenedStore.GetLatestCheck(pair.Id), clock.Now).DueAt).ToArray();
        Assert.All(deadlines, deadline => Assert.InRange(deadline, Utc(8, 5), Utc(8, 7)));
        Assert.Equal(deadlines.Min(), wakeAt);
    }

    [Fact]
    public async Task AddingPetitPlanetChecksItImmediatelyAndKeepsTheExistingZzzDeadline()
    {
        var token = TestContext.Current.CancellationToken;
        var html = await ReadFixture(token, "petit-planet-codes.html");
        Assert.True(store.ApplySnapshot(Pair.Id, new DateOnly(2026, 12, 7), 1, new PromoCodeSnapshot([], null)));
        var previousCheck = store.GetLatestCheck(Pair.Id);
        var previousDue = ReadPersistedSchedule().Next(Pair.Id, previousCheck, clock.Now).DueAt;
        var reopened = OpenStore(Pair, PetitPlanet);
        var schedule = ReadPersistedSchedule();
        var handler = new RoutingHandler(_ => Reply(HttpStatusCode.OK, html));
        using var client = new HttpClient(handler);
        using var worker = CreateGame8Worker(client, reopened, schedule);

        var due = await worker.RunDueChecksAsync(token);

        Assert.Equal(PetitPlanet.Game8Url, Assert.Single(handler.Requests));
        Assert.Equal(previousCheck, reopened.GetLatestCheck(Pair.Id));
        Assert.Equal(previousDue, schedule.Next(Pair.Id, reopened.GetLatestCheck(Pair.Id), clock.Now).DueAt);
        var planetCheck = Assert.IsType<CheckCycle>(reopened.GetLatestCheck(PetitPlanet.Id));
        Assert.Equal(CheckResult.Succeeded, planetCheck.Result);
        var planetDue = schedule.Next(PetitPlanet.Id, planetCheck, clock.Now).DueAt;
        Assert.Equal(new[] { previousDue, planetDue }.Min(), due);
    }

    [Fact]
    public async Task ChallengeDelaysOnlyThisArticleAcrossRestartAndExcludesSecrets()
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new StubHandler(() =>
        {
            var response = Reply(HttpStatusCode.Accepted, "secret-body");
            response.Headers.Add("Set-Cookie", "session=secret-cookie");
            response.Headers.Add("x-amzn-waf-action", "challenge");
            response.Headers.Add("Server", "CloudFront");
            response.Headers.Add("Retry-After", "7200");
            return response;
        });
        using var client = new HttpClient(handler);
        var due = clock.Now.AddHours(2);
        Assert.Equal(due, await CreateCheck(client, store).RunIfDueAsync(Pair, token));
        var reopened = OpenStore(Pair, PetitPlanet);
        var failure = Assert.IsType<CheckCycle>(reopened.GetLatestCheck(Pair.Id));
        Assert.Equal(due, failure.NextAttemptAt);
        Assert.Contains("x-amzn-waf-action=challenge", failure.Diagnostic);
        Assert.Contains("Server=CloudFront", failure.Diagnostic);
        Assert.Contains("Content-Type=text/html", failure.Diagnostic);
        Assert.Contains("Content-Length=11", failure.Diagnostic);
        Assert.Contains("Retry-After=7200", failure.Diagnostic);
        Assert.DoesNotContain("secret", failure.Diagnostic);
        clock.Now = due.AddMinutes(-1);
        var check = CreateCheck(client, reopened);
        Assert.Equal(due, await check.RunIfDueAsync(Pair, token));
        Assert.Equal(1, handler.Calls);
        await check.RunIfDueAsync(PetitPlanet, token);
        Assert.Equal(2, handler.Calls);
    }

    [Theory]
    [InlineData("Tue, 08 Dec 2026 10:00:00 GMT", 8, 10)]
    [InlineData("120", 7, 6)]
    [InlineData("invalid", 7, 6)]
    public async Task RetryAfterCanExtendTheHourlyDelayPastTheDailySlot(string value, int day, int hour)
    {
        var handler = new StubHandler(() =>
        {
            var response = Reply(HttpStatusCode.TooManyRequests, "");
            response.Headers.TryAddWithoutValidation("Retry-After", value);
            return response;
        });
        using var client = new HttpClient(handler);
        var token = TestContext.Current.CancellationToken;
        var check = CreateCheck(client, store);
        var due = Utc(day, hour);
        Assert.Equal(due, await check.RunIfDueAsync(Pair, token));
        clock.Now = due.AddSeconds(-1);
        Assert.Equal(due, await check.RunIfDueAsync(Pair, token));
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.Accepted, new int[] { 1, 2, 4, 6, 8 })]
    [InlineData(HttpStatusCode.ServiceUnavailable, new int[] { 1, 1, 1, 1, 1 })]
    public async Task RetryIntervalsDependOnStatusAndResetEachCycle(HttpStatusCode status, int[] hours)
    {
        var handler = new StubHandler(() => Reply(status, ""));
        using var client = new HttpClient(handler);
        var check = CreateCheck(client, store);
        var token = TestContext.Current.CancellationToken;

        for (var attempt = 1; attempt <= 6; attempt++)
        {
            var now = clock.Now;
            var due = await check.RunIfDueAsync(Pair, token);
            Assert.Equal(attempt, handler.Calls);
            var stored = Assert.IsType<CheckCycle>(store.GetLatestCheck(Pair.Id));
            Assert.Equal(new DateOnly(2026, 12, 7), stored.Date);
            Assert.Equal(attempt, stored.Attempt);
            if (attempt < 6)
            {
                Assert.Equal(CheckResult.Retry, stored.Result);
                Assert.Equal(now.AddHours(hours[attempt - 1]), due);
                Assert.Equal(due, stored.NextAttemptAt);
                check = CreateCheck(client, OpenStore());
                clock.Now = due.AddTicks(-1);
                Assert.Equal(due, await check.RunIfDueAsync(Pair, token));
                Assert.Equal(attempt, handler.Calls);
            }
            else
            {
                Assert.Equal(CheckResult.Failed, stored.Result);
                Assert.Null(stored.NextAttemptAt);
                Assert.Equal(Utc(8, 6), due);
            }

            clock.Now = due;
        }

        Assert.Equal(clock.Now.AddHours(1), await check.RunIfDueAsync(Pair, token));
        Assert.Equal(7, handler.Calls);
        Assert.Equal(new DateOnly(2026, 12, 8), store.GetLatestCheck(Pair.Id)?.Date);
        Assert.Equal(1, store.GetLatestCheck(Pair.Id)?.Attempt);
        Assert.Null(store.GetCatalog(Pair.Id).LastSuccessfulAt);
    }

    [Fact]
    public async Task StartingBeforeTheDailyTimeConsumesTheCurrentLocalCycle()
    {
        var token = TestContext.Current.CancellationToken;
        var html = await ReadFixture(token);
        using var client = new HttpClient(new StubHandler(() => Reply(HttpStatusCode.OK, html)));
        var check = CreateCheck(client, store);
        clock.Now = Utc(7, 2);

        Assert.Equal(Utc(8, 6), await check.RunIfDueAsync(Pair, token));
        Assert.Equal(new DateOnly(2026, 12, 7), store.GetLatestCheck(Pair.Id)?.Date);
    }

    [Theory]
    [InlineData(28, 29, 1, 0)] // Spring gap: 02:30 becomes 03:00 local.
    [InlineData(24, 25, 0, 30)] // Fall overlap: use the first 02:30 local.
    public void DailyTimeHandlesDaylightSavingTransitions(int previousDay, int transitionDay, int hour, int minute)
    {
        var month = transitionDay == 29 ? 3 : 10;
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var schedule = new DailyCheckSchedule(new TimeOnly(2, 30), zone, (_, _) => TimeSpan.Zero);
        var previous = new DateTimeOffset(2026, month, previousDay, 5, 0, 0, TimeSpan.Zero);
        var last = new CheckCycle(DateOnly.FromDateTime(previous.UtcDateTime), 1, previous, null, CheckResult.Succeeded, null);

        var next = schedule.Next(Pair.Id, last, previous);

        Assert.Equal(new DateTimeOffset(2026, month, transitionDay, hour, minute, 0, TimeSpan.Zero), next.DueAt);
    }

    [Fact]
    public void JitterUsesBothSidesOfTheConfiguredTime()
    {
        var schedule = DailyCheckSchedule.WithJitter(new TimeOnly(9, 0), Moscow, new byte[32]);
        var offsets = Enumerable.Range(1, 20).Select(day =>
        {
            var finished = Utc(day, 8);
            var date = new DateOnly(2026, 12, day);
            var completed = new CheckCycle(date, 1, finished, null, CheckResult.Succeeded, null);
            var due = schedule.Next(Pair.Id, completed, finished);
            Assert.Equal(date.AddDays(1), due.Date);
            return due.DueAt - Utc(day + 1, 6);
        }).ToArray();

        Assert.All(offsets, offset => Assert.InRange(offset, TimeSpan.FromHours(-1), TimeSpan.FromHours(1)));
        Assert.Contains(offsets, offset => offset < TimeSpan.Zero);
        Assert.Contains(offsets, offset => offset > TimeSpan.Zero);
    }

    [Fact]
    public void ReopeningTheSameDatabaseKeepsTheNextJitteredSlot()
    {
        var database = new SqliteDatabase(path, DatabaseKey);
        Assert.True(store.ApplySnapshot(Pair.Id, new DateOnly(2026, 12, 7), 1, new PromoCodeSnapshot([], null)));
        var seed = database.ReadScheduleSeed();
        var first = DailyCheckSchedule.WithJitter(new TimeOnly(9, 0), Moscow, seed);
        var next = first.Next(Pair.Id, store.GetLatestCheck(Pair.Id), clock.Now);

        var reopenedStore = OpenStore();
        var reopenedDatabase = new SqliteDatabase(path, DatabaseKey);
        var reopenedSeed = reopenedDatabase.ReadScheduleSeed();
        var restarted = DailyCheckSchedule.WithJitter(new TimeOnly(9, 0), Moscow, reopenedSeed);

        Assert.Equal(seed, reopenedSeed);
        Assert.Equal(next, restarted.Next(Pair.Id, reopenedStore.GetLatestCheck(Pair.Id), clock.Now));
    }

    [Theory]
    [InlineData(0, 20, -60, 7, 20, 20)] // December 8 cycle at 23:20 on December 7 in Moscow.
    [InlineData(23, 30, 60, 8, 21, 30)] // December 8 cycle at 00:30 on December 9 in Moscow.
    public void JitterCanCrossMidnightWithoutChangingTheCycleDate(
        int baseHour, int baseMinute, int offsetMinutes, int utcDay, int utcHour, int utcMinute)
    {
        var schedule = new DailyCheckSchedule(new TimeOnly(baseHour, baseMinute), Moscow,
            (_, _) => TimeSpan.FromMinutes(offsetMinutes));
        var dueAt = Utc(utcDay, utcHour).AddMinutes(utcMinute);
        var latest = new CheckCycle(new DateOnly(2026, 12, 7), 1, Utc(7, 18), null, CheckResult.Succeeded, null);
        var expected = new ScheduledCheck(new DateOnly(2026, 12, 8), 1, dueAt);

        Assert.Equal(expected, schedule.Next(Pair.Id, latest, dueAt.AddTicks(-1)));
        Assert.Equal(expected, schedule.Next(Pair.Id, latest, dueAt));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OversizedPagePreservesCatalogAndSchedulesRetry(bool withContentLength)
    {
        var token = TestContext.Current.CancellationToken;
        var html = await ReadFixture(token);
        var handler = new StubHandler(() => Reply(HttpStatusCode.OK, html));
        using var client = new HttpClient(handler);
        var check = CreateCheck(client, store);
        clock.Now = await check.RunIfDueAsync(Pair, token);
        var previous = store.GetCatalog(Pair.Id);

        handler.Response = () =>
        {
            var response = Reply(HttpStatusCode.OK, html.PadRight(Game8PageClient.MaxHtmlBytes + 1));
            if (!withContentLength)
            {
                response.Content.Headers.ContentLength = null;
            }

            return response;
        };

        Assert.Equal(clock.Now.AddHours(1), await check.RunIfDueAsync(Pair, token));
        Assert.Equal(CheckResult.Retry, store.GetLatestCheck(Pair.Id)?.Result);
        var catalog = store.GetCatalog(Pair.Id);
        Assert.Equal(previous.LastSuccessfulAt, catalog.LastSuccessfulAt);
        Assert.Equal(previous.ActiveCodes.Select(code => code.Key), catalog.ActiveCodes.Select(code => code.Key));
    }

    [Fact]
    public async Task RestartResumesHourlyRetryAndPartialHtmlPreservesTheLastSuccess()
    {
        var token = TestContext.Current.CancellationToken;
        var html = await ReadFixture(token);
        var handler = new StubHandler(() => Reply(HttpStatusCode.OK, html));
        using var client = new HttpClient(handler);
        var check = CreateCheck(client, store);
        store.Subscribe(123, Pair.Id);
        Assert.Equal(Utc(8, 6), await check.RunIfDueAsync(Pair, token));
        var firstSuccess = store.GetCatalog(Pair.Id).LastSuccessfulAt;
        var firstBatch = store.GetLatestBatch(Pair.Id)?.Id;
        var firstJob = Assert.Single(store.GetDueImmediateDeliveries(10)).Id;

        handler.Response = () => Reply(HttpStatusCode.OK, "<html>Please wait</html>");
        clock.Now = Utc(8, 6);
        Assert.Equal(Utc(8, 7), await check.RunIfDueAsync(Pair, token));
        Assert.Equal(2, handler.Calls);

        var reopened = OpenStore();
        var restartedCheck = CreateCheck(client, reopened);
        clock.Now = Utc(8, 6).AddMinutes(30);
        Assert.Equal(Utc(8, 7), await restartedCheck.RunIfDueAsync(Pair, token));
        Assert.Equal(2, handler.Calls);
        Assert.Equal(firstSuccess, reopened.GetCatalog(Pair.Id).LastSuccessfulAt);
        Assert.Equal(firstBatch, reopened.GetLatestBatch(Pair.Id)?.Id);
        Assert.Equal(firstJob, Assert.Single(reopened.GetDueImmediateDeliveries(10)).Id);

        handler.Response = () => Reply(HttpStatusCode.OK, html);
        clock.Now = Utc(8, 7);
        Assert.Equal(Utc(9, 6), await restartedCheck.RunIfDueAsync(Pair, token));
        Assert.Equal(3, handler.Calls);
        Assert.Equal(2, reopened.GetLatestCheck(Pair.Id)?.Attempt);
        Assert.Equal(CheckResult.Succeeded, reopened.GetLatestCheck(Pair.Id)?.Result);
        Assert.Equal(clock.Now, reopened.GetCatalog(Pair.Id).LastSuccessfulAt);
        Assert.Equal(firstBatch, reopened.GetLatestBatch(Pair.Id)?.Id);
        Assert.Equal(firstJob, Assert.Single(reopened.GetDueImmediateDeliveries(10)).Id);
    }

    [Fact]
    public async Task PetitPlanetExpiryRemovesOnlyTheExpiredCodeBetweenChecks()
    {
        clock.Now = Utc(17, 15);
        var token = TestContext.Current.CancellationToken;
        // Реальный код из декабрьского снимка уже входит в начальный архив.
        var html = (await ReadFixture(token, "petit-planet-expiry.html")).Replace("8BPTGJZNWM8Z", "TIMEDCODE");
        var handler = new StubHandler(() => Reply(HttpStatusCode.OK, html));
        using var client = new HttpClient(handler);
        var storage = OpenStore(Pair, PetitPlanet);
        await CreateCheck(client, storage).RunIfDueAsync(PetitPlanet, token);

        var deadline = Utc(17, 16).AddMinutes(-1);
        clock.Now = deadline.AddTicks(-1);
        Assert.Equal(3, storage.GetCatalog(PetitPlanet.Id).ActiveCodes.Count);
        clock.Now = deadline;
        var reopened = OpenStore(Pair, PetitPlanet);
        Assert.Equal(["PTPLCOZYGIFT", "PTPL1204LIFE3"], reopened.GetCatalog(PetitPlanet.Id).ActiveCodes.Select(code => code.Key));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task ConflictingPetitPlanetDatesCannotReplaceTheLastSuccessfulCatalog()
    {
        const string duplicate = """
            <tr>
                <td><input class="a-clipboard__textInput" value="PTPL1204LIFE3"><b>Date Added</b>: 12/9</td>
                <td><div class="align"><img data-src="/quartz.png">Quartz x3</div></td>
            </tr>
            """;
        var token = TestContext.Current.CancellationToken;
        var html = await ReadFixture(token, "petit-planet-codes.html");
        var handler = new StubHandler(() => Reply(HttpStatusCode.OK, html));
        using var client = new HttpClient(handler);
        var storage = OpenStore(Pair, PetitPlanet);
        storage.Subscribe(123, PetitPlanet.Id);
        var check = CreateCheck(client, storage);
        clock.Now = await check.RunIfDueAsync(PetitPlanet, token);
        var previous = storage.GetCatalog(PetitPlanet.Id);
        var batch = Assert.IsType<BatchView>(storage.GetLatestBatch(PetitPlanet.Id));
        var queued = Assert.Single(storage.GetDueImmediateDeliveries(10));

        handler.Response = () => Reply(HttpStatusCode.OK, html.Insert(html.IndexOf("</table>", StringComparison.Ordinal), duplicate));

        Assert.Equal(clock.Now.AddHours(1), await check.RunIfDueAsync(PetitPlanet, token));
        var failure = Assert.IsType<CheckCycle>(storage.GetLatestCheck(PetitPlanet.Id));
        Assert.Equal(CheckResult.Retry, failure.Result);
        Assert.Contains("contradictory added dates for PTPL1204LIFE3", failure.Diagnostic);
        var catalog = storage.GetCatalog(PetitPlanet.Id);
        Assert.Equal(previous.LastSuccessfulAt, catalog.LastSuccessfulAt);
        Assert.Equal(previous.ActiveCodes.Select(code => (code.Key, code.SourceDateAdded)),
            catalog.ActiveCodes.Select(code => (code.Key, code.SourceDateAdded)));
        Assert.Equal(batch.Id, storage.GetLatestBatch(PetitPlanet.Id)?.Id);
        Assert.Equal(queued.Id, Assert.Single(storage.GetDueImmediateDeliveries(10)).Id);
    }

    [Fact]
    public async Task OverdueRetryAndMissedDailyCyclesBecomeOneCheck()
    {
        clock.Now = Utc(7, 23);
        var token = TestContext.Current.CancellationToken;
        var html = await ReadFixture(token);
        var handler = new StubHandler(() => Reply(HttpStatusCode.Accepted, ""));
        using var client = new HttpClient(handler);
        var check = CreateCheck(client, store);
        Assert.Equal(Utc(8, 0), await check.RunIfDueAsync(Pair, token));

        clock.Now = Utc(10, 10);
        handler.Response = () => Reply(HttpStatusCode.OK, html);
        Assert.Equal(Utc(11, 6), await check.RunIfDueAsync(Pair, token));
        Assert.Equal(Utc(11, 6), await check.RunIfDueAsync(Pair, token));

        Assert.Equal(2, handler.Calls);
        Assert.Equal(new DateOnly(2026, 12, 10), store.GetLatestCheck(Pair.Id)?.Date);
        Assert.Equal(1, store.GetLatestCheck(Pair.Id)?.Attempt);
    }

    [Fact]
    public async Task RunningRetryThatCrossesTheDailyBoundaryCountsAsTheNewCycle()
    {
        var token = TestContext.Current.CancellationToken;
        var html = await ReadFixture(token);
        var handler = new StubHandler(() => Reply(HttpStatusCode.Accepted, ""));
        using var client = new HttpClient(handler);
        var check = CreateCheck(client, store);
        clock.Now = Utc(8, 5).AddMinutes(-1);
        Assert.True(store.RecordCheckFailure(Pair.Id, new DateOnly(2026, 12, 7), 1, Utc(8, 6).AddMinutes(-1), "Timeout"));

        clock.Now = Utc(8, 6).AddMinutes(-1);
        handler.Response = () =>
        {
            clock.Now = Utc(8, 6);
            return Reply(HttpStatusCode.OK, html);
        };

        Assert.Equal(Utc(9, 6), await check.RunIfDueAsync(Pair, token));
        Assert.Equal(1, handler.Calls);
        Assert.Equal(new DateOnly(2026, 12, 8), store.GetLatestCheck(Pair.Id)?.Date);
        Assert.Equal(1, store.GetLatestCheck(Pair.Id)?.Attempt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedBodyReadPreservesCatalogAndOnlyTimeoutRecordsAFailure(bool stopHost)
    {
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stopped.CancelAfter(TimeSpan.FromSeconds(10));
        var html = await ReadFixture(stopped.Token);
        var handler = new StubHandler(() => Reply(HttpStatusCode.OK, html));
        using var client = new HttpClient(handler) { Timeout = stopHost ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(2) };
        var check = CreateCheck(client, store);
        clock.Now = await check.RunIfDueAsync(Pair, stopped.Token);
        var previousCheck = store.GetLatestCheck(Pair.Id);
        var previousCatalog = store.GetCatalog(Pair.Id);
        var body = new WaitingHtmlContent();
        handler.Response = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = body };

        var attempt = check.RunIfDueAsync(Pair, stopped.Token);
        await body.Reading.WaitAsync(stopped.Token);

        if (stopHost)
        {
            await stopped.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt);
            Assert.Equal(previousCheck, store.GetLatestCheck(Pair.Id));
        }
        else
        {
            Assert.Equal(clock.Now.AddHours(1), await attempt);
            var failure = Assert.IsType<CheckCycle>(store.GetLatestCheck(Pair.Id));
            Assert.Equal(CheckResult.Retry, failure.Result);
            Assert.Equal("Game8 request timed out.", failure.Diagnostic);
        }

        Assert.True(body.ReadWasCancelled);
        Assert.Equal(2, handler.Calls);
        var catalog = store.GetCatalog(Pair.Id);
        Assert.Equal(previousCatalog.LastSuccessfulAt, catalog.LastSuccessfulAt);
        Assert.Equal(previousCatalog.ActiveCodes.Select(code => code.Key), catalog.ActiveCodes.Select(code => code.Key));
    }

    [Fact]
    public async Task UnsupportedHtmlEncodingIsRecordedAsAFailedAttempt()
    {
        using var client = new HttpClient(new StubHandler(() =>
        {
            var response = Reply(HttpStatusCode.OK, "<html></html>");
            response.Content.Headers.ContentType!.CharSet = "not-a-real-charset";
            return response;
        }));
        var check = CreateCheck(client, store);

        Assert.Equal(Utc(7, 6), await check.RunIfDueAsync(Pair, TestContext.Current.CancellationToken));
        Assert.Contains("unsupported character encoding", store.GetLatestCheck(Pair.Id)?.Diagnostic);
    }

    private PromoCodeStore OpenStore(params PromoGame[] games)
    {
        var database = new SqliteDatabase(path, DatabaseKey);
        database.Initialize(Moscow, games.Length == 0 ? [Pair] : games);
        return new PromoCodeStore(database, clock, Moscow);
    }

    private DailyCheckSchedule ReadPersistedSchedule() =>
        DailyCheckSchedule.WithJitter(new TimeOnly(9, 0), Moscow, new SqliteDatabase(path, DatabaseKey).ReadScheduleSeed());

    private Worker CreateGame8Worker(HttpClient client, PromoCodeStore storage, DailyCheckSchedule schedule) =>
        new(CreateCheck(client, storage, schedule), [Pair, PetitPlanet], clock);

    private ScheduledPromoCodeCheck CreateCheck(HttpClient client, PromoCodeStore storage, DailyCheckSchedule? schedule = null) =>
        new([new Game8Source(new Game8PageClient(client), new Game8PageParser())], storage, schedule ?? Schedule, clock,
            NullLogger<ScheduledPromoCodeCheck>.Instance);

    private static Task<string> ReadFixture(CancellationToken token, string name = "zzz-codes.html") =>
        File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Game8", name), token);

    private static DateTimeOffset Utc(int day, int hour) => new(2026, 12, day, hour, 0, 0, TimeSpan.Zero);

    private static HttpResponseMessage Reply(HttpStatusCode status, string html) => new(status)
    {
        Content = new StringContent(html, Encoding.UTF8, "text/html")
    };

    public void Dispose()
    {
        using var connection = new SqliteDatabase(path, DatabaseKey).CreateConnection();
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

    private sealed class StubHandler(Func<HttpResponseMessage> response) : HttpMessageHandler
    {
        public Func<HttpResponseMessage> Response { get; set; } = response;
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            return Task.FromResult(Response());
        }
    }

    private sealed class WaitingHtmlContent : HttpContent
    {
        private readonly TaskCompletionSource reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Reading => reading.Task;
        public bool ReadWasCancelled { get; private set; }

        public WaitingHtmlContent() =>
            Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/html");

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            Assert.True(cancellationToken.CanBeCanceled);
            reading.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            finally
            {
                ReadWasCancelled = cancellationToken.IsCancellationRequested;
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class RoutingHandler(Func<Uri, HttpResponseMessage> route) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request.RequestUri!);
            return Task.FromResult(route(request.RequestUri!));
        }
    }

    private sealed class StubSource(string sourceId) : IPromoCodeSource
    {
        public string SourceId => sourceId;
        public List<PromoGame> Requests { get; } = [];

        public Task<PromoCodeSnapshot> ReadSnapshotAsync(PromoGame pair, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(pair);
            if (Requests.Count == 1)
            {
                throw new HttpRequestException("Temporary error from the second source.");
            }

            var code = new PromoCode("3BRINGER1202", "3BRINGER1202", null, [new("Polychrome", 3, null)],
                PromoCodeSection.Active, null, null, false);
            return Task.FromResult(new PromoCodeSnapshot([code], null));
        }
    }
}
