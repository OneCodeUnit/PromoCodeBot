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
    private static readonly PromoCodePair Pair = PromoCodePair.ZenlessZoneZeroGame8;
    private static readonly PromoCodePair PetitPlanet = PromoCodePair.PetitPlanetGame8;
    private static readonly TimeZoneInfo Moscow = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");
    private static readonly DailyCheckSchedule Schedule = new(new TimeOnly(9, 0), Moscow, (_, _) => TimeSpan.Zero);
    private readonly string path = Path.Combine(Path.GetTempPath(), $"promocodebot-schedule-{Guid.NewGuid():N}", "bot.db");
    private readonly TestClock clock = new(Utc(7, 5));
    private readonly PromoCodeStore store;

    public ScheduledPromoCodeCheckTests() => store = OpenStore();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Game8FallbackStartsAfterTwoRetriesAndPreservesSubscriptions(bool validBackup)
    {
        var token = TestContext.Current.CancellationToken;
        var game8 = await ReadFixture(token);
        var original = new Game8PageParser().Parse(game8, Pair);
        store.ApplySnapshot(Pair.Id, new DateOnly(2026, 12, 6), 1, original);
        clock.Now = Utc(7, 6);
        var existing = store.GetCatalog(Pair.Id).ActiveCodes.Select(code => code.Key).ToArray();
        store.Subscribe(123, Pair.Id, SubscriptionFormat.Link);
        var before = store.GetDueImmediateDeliveries(10).Count;
        var url = new Uri("https://www.prydwen.gg/zenless/codes");
        var recovered = false;
        var handler = new RoutingHandler(uri =>
        {
            if (uri == Pair.SourceUrl)
            {
                return recovered ? Reply(HttpStatusCode.OK, game8) : Reply(HttpStatusCode.Accepted, "");
            }
            Assert.Equal(url, uri);
            return Reply(HttpStatusCode.OK, validBackup
                ? FallbackSourceTests.Prydwen(url.AbsoluteUri, "NEW2026", existing[0].ToLowerInvariant())
                : "<html>challenge</html>");
        });
        using var client = new HttpClient(handler);
        async Task<DateTimeOffset> RunAfterRestart()
        {
            var check = new ScheduledPromoCodeCheck([new Game8Source(new Game8PageClient(client), new Game8PageParser())],
                OpenStore(), Schedule, clock, NullLogger<ScheduledPromoCodeCheck>.Instance,
                new FallbackSource(new Game8PageClient(client)));
            return await check.RunIfDueAsync(Pair, token);
        }

        clock.Now = await RunAfterRestart();
        clock.Now = await RunAfterRestart();
        Assert.Equal([Pair.SourceUrl, Pair.SourceUrl], handler.Requests);
        var due = await RunAfterRestart();
        Assert.Equal([Pair.SourceUrl, Pair.SourceUrl, Pair.SourceUrl, url], handler.Requests);
        var catalog = store.GetCatalog(Pair.Id);
        Assert.All(existing, key => Assert.Contains(catalog.ActiveCodes, code => code.Key == key));
        if (validBackup)
        {
            Assert.Equal(Utc(8, 6), due);
            Assert.Equal(CheckResult.Succeeded, store.GetLatestCheck(Pair.Id)?.Result);
            Assert.Equal("NEW2026", Assert.Single(store.GetLatestBatch(Pair.Id)!.ActiveCodes).Key);
            Assert.Equal(before + 1, store.GetDueImmediateDeliveries(10).Count);
        }
        else
        {
            Assert.Equal(clock.Now.AddHours(4), due);
            Assert.Equal(CheckResult.Retry, store.GetLatestCheck(Pair.Id)?.Result);
            Assert.Equal(existing.Length, catalog.ActiveCodes.Count);
            Assert.Equal(before, store.GetDueImmediateDeliveries(10).Count);
        }

        recovered = true;
        clock.Now = due;
        await RunAfterRestart();
        Assert.Equal(5, handler.Requests.Count);
        Assert.Equal(Pair.SourceUrl, handler.Requests.Last());
        Assert.Equal(existing, store.GetCatalog(Pair.Id).ActiveCodes.Select(code => code.Key));
    }

    [Fact]
    public async Task FallbackSuccessPreservesGame8RetryAfterAcrossCycles()
    {
        var token = TestContext.Current.CancellationToken;
        var date = new DateOnly(2026, 12, 7);
        clock.Now = Utc(7, 9);
        Assert.True(store.RecordCheckFailure(Pair.Id, date, 2, clock.Now, "Timeout"));
        var handler = new RoutingHandler(uri =>
        {
            if (uri != Pair.SourceUrl)
            {
                return Reply(HttpStatusCode.OK, FallbackSourceTests.Prydwen(uri.AbsoluteUri, "NEW2026"));
            }
            var response = Reply(HttpStatusCode.ServiceUnavailable, "");
            response.Headers.Add("Retry-After", "86400");
            return response;
        });
        using var client = new HttpClient(handler);
        var check = new ScheduledPromoCodeCheck([new Game8Source(new Game8PageClient(client), new Game8PageParser())],
            store, Schedule, clock, NullLogger<ScheduledPromoCodeCheck>.Instance,
            new FallbackSource(new Game8PageClient(client)));
        Assert.Equal(Utc(8, 9), await check.RunIfDueAsync(Pair, token));
        Assert.Equal(CheckResult.Succeeded, store.GetLatestCheck(Pair.Id)?.Result);
        Assert.Equal(Utc(8, 9), OpenStore().GetLatestCheck(Pair.Id)?.RetryAfter);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.Accepted, "challenge", true)]
    [InlineData(HttpStatusCode.Accepted, "captcha", false)]
    [InlineData(HttpStatusCode.Accepted, null, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "challenge", false)]
    [InlineData(HttpStatusCode.BadGateway, null, false)]
    public async Task OnlyConfirmedWafChallengeSkipsBothRetries(HttpStatusCode status, string? action, bool immediate)
    {
        clock.Now = Utc(7, 9);
        var backup = FallbackSource.For(Pair)!.SourceUrl;
        var handler = new RoutingHandler(uri =>
        {
            if (uri == backup)
            {
                return Reply(HttpStatusCode.OK, FallbackSourceTests.Prydwen(uri.AbsoluteUri, "BACKUP"));
            }
            var response = Reply(status, "");
            if (action is not null)
            {
                response.Headers.Add("x-amzn-waf-action", action);
            }
            return response;
        });
        using var client = new HttpClient(handler);
        var check = new ScheduledPromoCodeCheck([new Game8Source(new Game8PageClient(client), new Game8PageParser())],
            store, Schedule, clock, NullLogger<ScheduledPromoCodeCheck>.Instance, new FallbackSource(new Game8PageClient(client)));
        var next = await check.RunIfDueAsync(Pair, TestContext.Current.CancellationToken);
        if (immediate)
        {
            Assert.Equal([Pair.SourceUrl, backup], handler.Requests);
            Assert.Equal("BACKUP", Assert.Single(store.GetCatalog(Pair.Id).ActiveCodes).Key);
            Assert.Equal(Utc(8, 6), next);
        }
        else
        {
            Assert.Equal([Pair.SourceUrl], handler.Requests);
            Assert.Equal(Utc(7, 10), next);
        }
    }

    [Fact]
    public async Task DailyPrimaryCooldownTriggersFallbackBeforeTheFirstRetry()
    {
        clock.Now = Utc(7, 9);
        var handler = new RoutingHandler(uri =>
        {
            if (uri != Pair.SourceUrl)
            {
                return Reply(HttpStatusCode.OK, FallbackSourceTests.Prydwen(uri.AbsoluteUri, "BACKUP"));
            }
            var response = Reply(HttpStatusCode.ServiceUnavailable, "");
            response.Headers.Add("Retry-After", "86400");
            return response;
        });
        using var client = new HttpClient(handler);
        var backup = FallbackSource.For(Pair)!.SourceUrl;
        var token = TestContext.Current.CancellationToken;
        for (var day = 7; day <= 8; day++)
        {
            var restarted = new ScheduledPromoCodeCheck([new Game8Source(new Game8PageClient(client), new Game8PageParser())],
                OpenStore(), Schedule, clock, NullLogger<ScheduledPromoCodeCheck>.Instance,
                new FallbackSource(new Game8PageClient(client)));
            var next = await restarted.RunIfDueAsync(Pair, token);
            Assert.Equal(Utc(day + 1, 9), next);
            clock.Now = next.AddMinutes(-1);
            Assert.Equal(next, await restarted.RunIfDueAsync(Pair, token));
            Assert.Equal((day - 6) * 2, handler.Requests.Count);
            clock.Now = next;
        }
        Assert.Equal([Pair.SourceUrl, backup, Pair.SourceUrl, backup], handler.Requests);
        Assert.Equal("BACKUP", Assert.Single(store.GetCatalog(Pair.Id).ActiveCodes).Key);
    }

    [Fact]
    public async Task FallbackCooldownSurvivesPrimaryRetriesAndRecovery()
    {
        clock.Now = Utc(7, 9);
        Assert.True(store.RecordCheckFailure(Pair.Id, new DateOnly(2026, 12, 7), 2, clock.Now, "Timeout"));
        var game8 = await ReadFixture(TestContext.Current.CancellationToken);
        var recovered = false;
        var handler = new RoutingHandler(uri =>
        {
            if (uri == Pair.SourceUrl)
            {
                return recovered ? Reply(HttpStatusCode.OK, game8) : Reply(HttpStatusCode.ServiceUnavailable, "");
            }
            var response = Reply(HttpStatusCode.TooManyRequests, "");
            response.Headers.Add("Retry-After", "86400");
            return response;
        });
        using var client = new HttpClient(handler);
        async Task<DateTimeOffset> RunAfterRestart() => await new ScheduledPromoCodeCheck(
            [new Game8Source(new Game8PageClient(client), new Game8PageParser())], OpenStore(), Schedule, clock,
            NullLogger<ScheduledPromoCodeCheck>.Instance, new FallbackSource(new Game8PageClient(client)))
            .RunIfDueAsync(Pair, TestContext.Current.CancellationToken);

        Assert.Equal(Utc(7, 10), await RunAfterRestart());
        Assert.Equal(Utc(8, 9), OpenStore().GetLatestCheck(Pair.Id)?.FallbackRetryAfter);
        Assert.Null(OpenStore().GetLatestCheck(Pair.Id)?.RetryAfter);
        clock.Now = Utc(7, 10);
        Assert.Equal(Utc(7, 11), await RunAfterRestart());
        recovered = true;
        clock.Now = Utc(7, 11);
        Assert.Equal(Utc(8, 6), await RunAfterRestart());
        Assert.Equal(CheckResult.Succeeded, OpenStore().GetLatestCheck(Pair.Id)?.Result);
        Assert.Equal(Utc(8, 9), OpenStore().GetLatestCheck(Pair.Id)?.FallbackRetryAfter);
        Assert.Equal([Pair.SourceUrl, FallbackSource.For(Pair)!.SourceUrl, Pair.SourceUrl, Pair.SourceUrl], handler.Requests);
    }

    [Fact]
    public async Task HostedWorkerChecksAtTheNearestDeadlineAndStopsWhileWaiting()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var zzzHtml = await ReadFixture(timeout.Token);
        var planetHtml = await ReadFixture(timeout.Token, "petit-planet-codes.html");
        var handler = new RoutingHandler(url => Reply(HttpStatusCode.OK, url == Pair.SourceUrl ? zzzHtml : planetHtml));
        using var client = new HttpClient(handler);
        var database = new SqliteDatabase(path, DatabaseKey);
        database.Initialize(Moscow, Pair, PetitPlanet);
        var timerClock = new TimerClock(clock.Now);
        var storage = new PromoCodeStore(database, timerClock, Moscow);
        var schedule = new DailyCheckSchedule(new TimeOnly(9, 0), Moscow,
            (pairId, _) => pairId == Pair.Id ? TimeSpan.Zero : TimeSpan.FromMinutes(30));
        var check = new ScheduledPromoCodeCheck([new Game8Source(new Game8PageClient(client, timerClock), new Game8PageParser())],
            storage, schedule, timerClock, NullLogger<ScheduledPromoCodeCheck>.Instance);
        using var worker = new Worker(check, [Pair, PetitPlanet], timerClock);

        await worker.StartAsync(timeout.Token);
        try
        {
            var betweenGames = await timerClock.Timers.Reader.ReadAsync(timeout.Token);
            Assert.Equal(TimeSpan.FromSeconds(1), betweenGames.DueAfter);
            Assert.Equal([Pair.SourceUrl], handler.Requests);
            Assert.Null(storage.GetLatestCheck(PetitPlanet.Id));
            timerClock.Now += betweenGames.DueAfter;
            betweenGames.Fire();

            var firstWait = await timerClock.Timers.Reader.ReadAsync(timeout.Token);
            Assert.Equal(Utc(8, 6) - timerClock.Now, firstWait.DueAfter);
            Assert.Equal([Pair.SourceUrl, PetitPlanet.SourceUrl], handler.Requests);

            timerClock.Now = Utc(8, 6).AddMinutes(-1);
            firstWait.Fire();
            var beforeDeadline = await timerClock.Timers.Reader.ReadAsync(timeout.Token);
            Assert.Equal(TimeSpan.FromMinutes(1), beforeDeadline.DueAfter);
            Assert.Equal(2, handler.Requests.Count);

            timerClock.Now = Utc(8, 6);
            beforeDeadline.Fire();
            var secondWait = await timerClock.Timers.Reader.ReadAsync(timeout.Token);
            Assert.Equal(TimeSpan.FromMinutes(30), secondWait.DueAfter);
            Assert.Equal([Pair.SourceUrl, PetitPlanet.SourceUrl, Pair.SourceUrl], handler.Requests);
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
            SourceId = "source2",
            SourceName = "Second source",
            SourceUrl = new Uri("https://source.example/zzz")
        };
        var storage = OpenStore(Pair, otherPair);
        var token = TestContext.Current.CancellationToken;
        var html = await ReadFixture(token);
        var game8 = new RoutingHandler(url => url == Pair.SourceUrl
            ? Reply(HttpStatusCode.OK, html)
            : throw new InvalidOperationException($"Unexpected Game8 request to {url}."));
        using var client = new HttpClient(game8);
        var otherSource = new StubSource(otherPair.SourceId);
        var check = new ScheduledPromoCodeCheck([new Game8Source(new Game8PageClient(client), new Game8PageParser()), otherSource],
            storage, Schedule, clock, NullLogger<ScheduledPromoCodeCheck>.Instance);
        using var worker = new Worker(check, [Pair, otherPair], clock);

        var retryAt = await worker.RunDueChecksAsync(token);
        Assert.Equal(clock.Now.AddHours(1), retryAt);
        Assert.Equal(Pair.SourceUrl, Assert.Single(game8.Requests));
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
        var handler = new RoutingHandler(url => fail && url == failing.SourceUrl
            ? Reply(HttpStatusCode.OK, "<html>Damaged article</html>")
            : Reply(HttpStatusCode.OK, url == PetitPlanet.SourceUrl ? planetHtml : zzzHtml));
        using var client = new HttpClient(handler);
        var schedule = ReadPersistedSchedule();
        using var worker = CreateGame8Worker(client, storage, schedule);

        var retryAt = clock.Now.AddHours(1);
        Assert.Equal(retryAt, await worker.RunDueChecksAsync(token));
        Assert.Equal([Pair.SourceUrl, PetitPlanet.SourceUrl], handler.Requests);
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
        Assert.Equal([Pair.SourceUrl, PetitPlanet.SourceUrl, failing.SourceUrl], handler.Requests);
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

        Assert.Equal(PetitPlanet.SourceUrl, Assert.Single(handler.Requests));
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
        store.Subscribe(123, Pair.Id, SubscriptionFormat.Text);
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
        storage.Subscribe(123, PetitPlanet.Id, SubscriptionFormat.Link);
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

    private PromoCodeStore OpenStore(params PromoCodePair[] pairs)
    {
        var database = new SqliteDatabase(path, DatabaseKey);
        database.Initialize(Moscow, pairs.Length == 0 ? [Pair] : pairs);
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
        public List<PromoCodePair> Requests { get; } = [];

        public Task<PromoCodeSnapshot> ReadSnapshotAsync(PromoCodePair pair, CancellationToken cancellationToken)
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
