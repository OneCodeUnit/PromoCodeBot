using PromoCodeBot.Catalog;
using PromoCodeBot.Game8;

namespace PromoCodeBot.Tests;

public sealed class Game8PageParserTests
{
    private const string TableHeader = "<tr><th>Code</th><th>Rewards</th></tr>";
    private const string RedemptionHeading = "<h2>How to Redeem Codes</h2>";
    private const string StreamNote = "<p class='a-paragraph'><b>STREAM</b> expires on <b>April 9, 2031</b> at <b>9:30 PM (UTC+8)</b>.</p>";
    private static readonly PromoGame Zzz = PromoGame.ZenlessZoneZero;
    private static readonly PromoGame PetitPlanet = PromoGame.PetitPlanet;
    private const string PetitPlanetChapterEnd = "<h2>How to Redeem Petit Planet Codes</h2>";
    private const string PetitPlanetStreamHeading = "<h3>Version 1.2 Livestream Codes</h3>";
    private readonly Game8PageParser parser = new();

    [Fact]
    public void ActiveCardDoesNotInheritAnExpiryNoticeFromAnotherSite()
    {
        const string expiredNote = "<p class='a-paragraph'><b>OLDSTREAM</b> has expired.</p>";
        var game8 = parser.Parse(Page(streamRows: Row("OLDSTREAM"), streamNotes: expiredNote), Zzz);
        var page = Zzz.Pages.Single(item => item.SourceId == "prydwen");
        var prydwen = CardSource.Parse(CardSourceTests.Prydwen(page.SourceUrl.AbsoluteUri, "OLDSTREAM"), page);
        var now = new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero);

        var snapshot = CatalogMerge.Combine([("game8", game8), ("prydwen", prydwen)], now);
        var active = Assert.Single(snapshot.Codes, code => code.Key == "OLDSTREAM" && code.IsActiveAt(now));
        var html = Assert.Single(Telegram.TelegramCards.Render("Коды", Zzz, [active]));
        Assert.Contains("code=OLDSTREAM", html);
        Assert.DoesNotContain("has expired", html);
    }

    [Fact]
    public async Task GenshinReadsActiveCodesAndAppliesTheSharedSpecialProgramDeadline()
    {
        var snapshot = parser.Parse(await ReadFixture("genshin-impact-codes.html"), PromoGame.GenshinImpact);

        var active = snapshot.Codes.Where(code => code.Sections == PromoCodeSection.Active).ToArray();
        Assert.Equal(["BDDXLL2RKD9S", "POYMANSXF877", "PJ2KEBRAYSRM", "CDOF4X83H7X2", "GENSHINGIFT"],
            active.Select(code => code.Code));
        Assert.Equal(["12-04", "11-25", "10-23", "11-19", null], active.Select(code => code.SourceDateAdded));
        Assert.Equal(["Primogem ×60", "Adventurer's Experience ×5"], active[0].Rewards.Select(reward => reward.DisplayText));

        var stream = snapshot.Codes.Where(code => code.Sections == PromoCodeSection.Livestream).ToArray();
        Assert.Equal(["THEWORLDSHELOVES", "CRYOARCHONAFS", "THEHEADMAID"], stream.Select(code => code.Code));
        var deadline = new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.FromHours(-4));
        Assert.All(stream, code =>
        {
            Assert.Equal(deadline, code.ExpiresAt);
            Assert.Equal(deadline.Offset, code.ExpiresAt?.Offset);
            Assert.True(code.IsActiveAt(deadline.AddSeconds(-1)));
            Assert.False(code.IsActiveAt(deadline));
        });
        Assert.Equal("Mora ×50,000", stream[^1].Rewards[^1].DisplayText);
    }

    [Fact]
    public async Task GenshinRejectsSpecialProgramCodesWithoutAReadableDeadline()
    {
        var html = (await ReadFixture("genshin-impact-codes.html")).Replace("UTC-4", "local time", StringComparison.Ordinal);
        var exception = Assert.Throws<InvalidDataException>(() => parser.Parse(html, PromoGame.GenshinImpact));

        Assert.Contains("one readable deadline", exception.Message);
    }

    [Fact]
    public async Task StarRailReadsAllActiveRowsAndSeparatesTheExpiredArchive()
    {
        var snapshot = parser.Parse(await ReadFixture("honkai-star-rail-codes.html"), PromoGame.HonkaiStarRail);

        Assert.Equal(["7B4VU9SSYEVT", "AeonAha", "OMEGA", "CREATIONNYMPH", "FAREWELL", "IFYOUAREREADINGTHIS", "STARRAILGIFT"],
            snapshot.Codes.Select(code => code.Code));
        Assert.All(snapshot.Codes, code => Assert.Equal(PromoCodeSection.Active, code.Sections));
        Assert.Equal("AEONAHA", snapshot.Codes[1].Key);
        Assert.Equal(["AHABLESSYOU", "NEVERGONNAGIVE", "NEVERGONNAMAKE"], snapshot.ArchivedKeys.Order());
        Assert.Equal(["Stellar Jade ×50", "Credit ×10,000"], snapshot.Codes[0].Rewards.Select(reward => reward.DisplayText));
        Assert.Equal(["Stellar Jade ×100", "Traveler's Guide ×4", "Bottled Soda ×5", "Credit ×50,000"],
            snapshot.Codes[^1].Rewards.Select(reward => reward.DisplayText));
    }

    [Theory]
    [InlineData("Livestream Redeem Codes", true)]
    [InlineData("Livestream Codes", true)]
    [InlineData("Livestream Codes", true, true)]
    [InlineData("Special gifts", false)]
    public async Task StarRailReadsTheLivestreamListWhenItAppearsBeforeTheArchive(string heading, bool recognized,
        bool hasSubheading = false)
    {
        var html = await ReadFixture("honkai-star-rail-codes.html");
        var start = html.IndexOf("<h3>HSR 4.7 Livestream Redeem Codes</h3>", StringComparison.Ordinal);
        var end = html.IndexOf("<p class=\"a-paragraph\"><a ", start, StringComparison.Ordinal);
        var streamSection = html[start..end].Replace("expired on", "expire on", StringComparison.Ordinal);
        if (hasSubheading)
        {
            streamSection = streamSection.Replace("<h3>HSR 4.7 Livestream Redeem Codes</h3>",
                "<h2>HSR 4.7 Livestream Codes</h2><h3>All 4.7 Livestream Redeem Codes</h3>", StringComparison.Ordinal);
        }
        var instructions = html.IndexOf("<h2>How to Redeem", StringComparison.Ordinal);
        var activeStreamHtml = html.Insert(instructions, hasSubheading ? streamSection : streamSection.Replace("Livestream Redeem Codes", heading));
        if (!recognized)
        {
            Assert.Throws<InvalidDataException>(() => parser.Parse(activeStreamHtml, PromoGame.HonkaiStarRail));
            return;
        }

        var snapshot = parser.Parse(activeStreamHtml, PromoGame.HonkaiStarRail);

        var stream = snapshot.Codes.Where(code => code.Sections == PromoCodeSection.Livestream).ToArray();
        Assert.Equal(["NEVERGONNAGIVE", "NEVERGONNAMAKE", "AHABLESSYOU"], stream.Select(code => code.Code));
        Assert.Empty(snapshot.ArchivedKeys);
        Assert.Equal(["Stellar Jades ×100", "Credits ×50,000"], stream[0].Rewards.Select(reward => reward.DisplayText));
        var deadline = new DateTimeOffset(2026, 10, 31, 10, 59, 0, TimeSpan.FromHours(-5));
        Assert.All(stream, code => Assert.Equal(deadline, code.ExpiresAt));
    }

    [Fact]
    public async Task PetitPlanetFixtureContainsTheCompleteActiveCodesTable()
    {
        var snapshot = parser.Parse(await ReadFixture("petit-planet-codes.html"), PetitPlanet);

        Assert.Equal(
            ["PTPL1204LIFE3", "PTPL1204PLANET", "PTPL1204GA", "PTPL1204MIRALA", "PTPL1204LOOPY", "PTPL1204WINX",
                "PTPL1204LIFESIM", "PTPL1204SMURFS", "PTPL1204MUFFIN", "PTPL1204CHIITAN", "EB6BZW2FK4YV",
                "PTPL1204COZY", "CUPTPL1204", "PTPL1204"],
            snapshot.Codes.Select(code => code.Key));
        Assert.All(snapshot.Codes, code =>
        {
            Assert.Equal(PromoCodeSection.Active, code.Sections);
            Assert.Null(code.Region);
        });
        AssertPetitPlanetCode(snapshot.Codes[0], "12-08", "Quartz ×3");
        AssertPetitPlanetCode(snapshot.Codes[1], "12-06", "Dough ×100", "Broken Seashell ×10");
        AssertPetitPlanetCode(snapshot.Codes[10], "12-04", "Sea Whistle ×1", "Lucasprout ×60");
        AssertPetitPlanetCode(snapshot.Codes[13], "11-01", "Curio Sea Whistle ×10");
        Assert.Equal("https://img.game8.co/mu3i92h47tu2izmt7l0ucyq2g84m", snapshot.Codes[1].Rewards[0].ImageUrl?.AbsoluteUri);
    }

    [Fact]
    public async Task PetitPlanetReadsAddedDatesAndIndividualDeadlinesFromTheSameCell()
    {
        var snapshot = parser.Parse(await ReadFixture("petit-planet-expiry.html"), PetitPlanet);

        Assert.Equal(["PTPLCOZYGIFT", "8BPTGJZNWM8Z", "PTPL1204LIFE3"], snapshot.Codes.Select(code => code.Key));
        AssertPetitPlanetCode(snapshot.Codes[0], "12-11", "Curio Sea Whistle ×5");
        AssertPetitPlanetCode(snapshot.Codes[1], "12-11", "Dough ×50");
        AssertPetitPlanetCode(snapshot.Codes[2], "12-08", "Quartz ×3");
        Assert.Equal(new DateTimeOffset(2027, 1, 5, 23, 59, 0, TimeSpan.FromHours(8)), snapshot.Codes[0].ExpiresAt);
        Assert.Equal(TimeSpan.FromHours(8), snapshot.Codes[0].ExpiresAt?.Offset);
        Assert.Equal(new DateTimeOffset(2026, 12, 17, 15, 59, 0, TimeSpan.Zero), snapshot.Codes[1].ExpiresAt);
        Assert.Null(snapshot.Codes[2].ExpiresAt);
    }

    [Theory]
    [InlineData("<h2>Petit Planet gift codes for version 2.0</h2>")]
    [InlineData("<h2>Petit Planet</h2><h4>Currently working gifts</h4>")]
    [InlineData("<h2>Latest codes</h2><h3>What works in Petit Planet today?</h3>")]
    public void PetitPlanetFindsTheCodesTableAcrossHeadingChanges(string headings)
    {
        var html = PetitPlanetPage(PetitPlanetRow("ALPHA"));
        var start = html.IndexOf("<h2>", StringComparison.Ordinal);
        var end = html.IndexOf("<table>", StringComparison.Ordinal);
        html = html[..start] + headings + "<table><tr><td>Event</td></tr></table>" + html[end..];

        Assert.Equal("ALPHA", Assert.Single(parser.Parse(html, PetitPlanet).Codes).Key);
    }

    [Theory]
    [InlineData("Unknown <b>Expiry</b>: Unknown")]
    [InlineData("2/29/2027 23:59 (UTC+8)")]
    [InlineData("12/17/2026 23:59")]
    [InlineData("1/5/2027 23:59 (UTC+15)")]
    [InlineData("")]
    public void PetitPlanetRejectsAmbiguousOrUnreadableExpiry(string expiry)
    {
        var html = PetitPlanetPage(PetitPlanetRow("ALPHA", $"<b>Date Added</b>: 12/1<br><b>Expiry</b>: {expiry}"));
        var exception = Assert.Throws<InvalidDataException>(() => parser.Parse(html, PetitPlanet));
        Assert.Contains("Active table row 1", exception.Message);
        Assert.Contains("expiry", exception.Message);
    }

    [Fact]
    public async Task GameSpecificRedemptionLinksIdentifyTheGameWhenBothHeadingsAreGeneric()
    {
        var source = await ReadFixture("petit-planet-expiry.html");
        var html = source.Replace("All Active Petit Planet Codes (December 2026)", "This month's gifts", StringComparison.Ordinal)
            .Replace("List of Working Redeem Codes", "Still available", StringComparison.Ordinal);

        Assert.Equal(3, parser.Parse(html, PetitPlanet).Codes.Count);
        Assert.Throws<InvalidDataException>(() => parser.Parse(html, PromoGame.GenshinImpact));
    }

    [Theory]
    [InlineData("genshin-impact-codes.html", "Genshin Impact Codes", "Latest Redeem Codes", 8)]
    [InlineData("honkai-star-rail-codes.html", "Active Redeem Codes for December 2026", "New HSR Codes in December 2026", 7)]
    [InlineData("zzz-codes.html", "Active Zenless Zone Zero Code (December 2026)", "All ZZZ Codes for 3.4 December 2026", 8)]
    public async Task ActiveTableDiscoveryAlsoHandlesRenamedSectionsForOtherGames(
        string fixture, string chapter, string subheading, int count)
    {
        var pair = fixture switch
        {
            "genshin-impact-codes.html" => PromoGame.GenshinImpact,
            "honkai-star-rail-codes.html" => PromoGame.HonkaiStarRail,
            _ => Zzz
        };
        var html = (await ReadFixture(fixture))
            .Replace(chapter, $"Working codes for {pair.GameName}", StringComparison.Ordinal)
            .Replace(subheading, "All gifts this month", StringComparison.Ordinal);

        Assert.Equal(count, parser.Parse(html, pair).Codes.Count);
    }

    [Theory]
    [InlineData("Expired Codes")]
    [InlineData("Archived Codes")]
    [InlineData("Inactive Codes")]
    [InlineData("Special Program Gift Codes")]
    [InlineData("Upcoming Codes")]
    public void PetitPlanetNeverUsesAnUnrelatedTableAsTheOnlyActiveTable(string title)
    {
        var html = PetitPlanetPage(PetitPlanetRow("OLD")).Replace("All Active Redeem Codes", title, StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => parser.Parse(html, PetitPlanet));
    }

    [Fact]
    public void PetitPlanetRejectsExtraCodeTablesEvenWhenALivestreamIsRecognized()
    {
        var stream = PetitPlanetStreamHeading + $"<table>{TableHeader}{PetitPlanetRow("STREAM")}</table>" + StreamNote;
        var other = $"<h3>Other gifts</h3><table>{TableHeader}{PetitPlanetRow("OTHER")}</table>";
        var html = PetitPlanetPage(PetitPlanetRow("ALPHA"), stream + other);
        var exception = Assert.Throws<InvalidDataException>(() => parser.Parse(html, PetitPlanet));
        Assert.Contains("found 2", exception.Message);
    }

    [Fact]
    public void PetitPlanetReadsReorderedFieldsAndIgnoresUnrelatedLines()
    {
        var html = PetitPlanetPage(PetitPlanetRow("ALPHA",
            "<b>Expiry</b>: 2/29/2028 09:00 (UTC-3:30) <b>Date Added</b>: 1/5<br><b>Source</b>: Event"));
        var code = Assert.Single(parser.Parse(html, PetitPlanet).Codes);
        Assert.Equal("01-05", code.SourceDateAdded);
        Assert.Equal(new DateTimeOffset(2028, 2, 29, 12, 30, 0, TimeSpan.Zero), code.ExpiresAt);
    }

    [Fact]
    public void PetitPlanetRejectsContradictoryRowAndLivestreamDeadlines()
    {
        var row = PetitPlanetRow("STREAM", "<b>Expiry</b>: 4/10/2031 21:30 (UTC+8)");
        var stream = PetitPlanetStreamHeading + $"<table>{TableHeader}{row}</table>" + StreamNote;
        var html = PetitPlanetPage(PetitPlanetRow("ALPHA"), stream);
        var exception = Assert.Throws<InvalidDataException>(() => parser.Parse(html, PetitPlanet));
        Assert.Contains("contradictory expiry times for STREAM", exception.Message);
    }

    [Fact]
    public void PetitPlanetCombinesLivestreamCodesAndStopsBeforeArchivedCodes()
    {
        const string note = "<p class='a-paragraph'><b>ALPHA</b> expires on <b>April 9, 2031</b> at <b>9:30 PM (UTC+8)</b>.</p>";
        const string archived = "<h2>Expired Codes</h2>" + PetitPlanetStreamHeading;
        var stream = "<h2>All 1.2 Codes</h2>" + PetitPlanetStreamHeading +
            $"<table>{TableHeader}{PetitPlanetRow("ALPHA")}{PetitPlanetRow("STREAM")}</table>" +
            note + "<p class='a-paragraph'><b>STREAM</b> has expired.</p>";
        var snapshot = parser.Parse(PetitPlanetPage(PetitPlanetRow("ALPHA", "<b>Date Added</b>: 2/29"), stream, archived),
            PetitPlanet);

        Assert.Collection(snapshot.Codes, code =>
        {
            Assert.Equal("ALPHA", code.Key);
            Assert.Equal(PromoCodeSection.Active | PromoCodeSection.Livestream, code.Sections);
            AssertPetitPlanetCode(code, "02-29", "Box ×2");
            Assert.Equal("https://game8.co/box.png", Assert.Single(code.Rewards).ImageUrl?.AbsoluteUri);
            Assert.Equal(TimeSpan.FromHours(8), code.ExpiresAt?.Offset);
            Assert.Equal(new DateTimeOffset(2031, 4, 9, 13, 30, 0, TimeSpan.Zero), code.ExpiresAt);
            Assert.False(code.DeclaredExpired);
        }, code =>
        {
            Assert.Equal("STREAM", code.Key);
            Assert.Equal(PromoCodeSection.Livestream, code.Sections);
            AssertPetitPlanetCode(code, null, "Box ×2");
            Assert.True(code.DeclaredExpired);
        });
    }

    [Theory]
    [InlineData("<h3>Special Program Gift Codes</h3>", true)]
    [InlineData("<h2>Version 1.2 Livestream Codes</h2>", false)]
    [InlineData("", true)]
    public void PetitPlanetRejectsUnrecognizedCodeTableBeforeInstructions(string heading, bool hasClipboard)
    {
        var row = hasClipboard ? PetitPlanetRow("STREAM") : "<tr><td>STREAM</td><td>Box ×2</td></tr>";
        var table = $"<table>{TableHeader}{row}</table>";
        var html = PetitPlanetPage(PetitPlanetRow("ALPHA"), $"<h2>All 1.2 Codes</h2>{heading}{table}",
            $"<h2>Expired Codes</h2>{table}");

        var error = Assert.Throws<InvalidDataException>(() => parser.Parse(html, PetitPlanet));
        Assert.Contains("without a livestream heading", error.Message);

        var withoutLivestream = PetitPlanetPage(PetitPlanetRow("ALPHA"), archive: $"<h2>Expired Codes</h2>{table}");
        Assert.Equal("ALPHA", Assert.Single(parser.Parse(withoutLivestream, PetitPlanet).Codes).Key);
    }

    [Theory]
    [InlineData("<b>Date Added</b>: 2/30")]
    [InlineData("<b>Date Added</b>: 12/8 or 12/9")]
    [InlineData("<b>Date Added</b>: 12/8 <b>Date Added</b>: 12/8")]
    [InlineData("<b>Date Added</b>")]
    public void PetitPlanetRejectsInvalidOrAmbiguousDates(string date)
    {
        var html = PetitPlanetPage(PetitPlanetRow("ALPHA") + PetitPlanetRow("BETA", date));
        var error = Assert.Throws<InvalidDataException>(() => parser.Parse(html, PetitPlanet));

        Assert.Contains("Active table row 2", error.Message);
        Assert.Contains("one valid month/day", error.Message);
    }

    [Theory]
    [InlineData(PetitPlanetChapterEnd, "", "active chapter boundary")]
    [InlineData("<h2>Petit Planet Codes</h2>", "<h2>Petit Planet Codes</h2><h2>Petit Planet 1.0 Codes</h2>", "heading for active codes")]
    [InlineData("All Active Redeem Codes</h3>", "All Active Redeem Codes</h3><h3>All Active Redeem Codes</h3>", "heading for all active codes")]
    [InlineData("Redeem Codes</th>", "Code</th>", "have Redeem Codes and Rewards columns")]
    [InlineData("> ×2", "> ×0", "positive quantity")]
    [InlineData("value='ALPHA'", "value='ALPHA BROKEN'", "clipboard input")]
    [InlineData(PetitPlanetChapterEnd, PetitPlanetStreamHeading + PetitPlanetStreamHeading + PetitPlanetChapterEnd, "heading for livestream codes")]
    [InlineData(PetitPlanetChapterEnd, PetitPlanetStreamHeading + PetitPlanetChapterEnd, "Livestream section must contain one codes table")]
    public void PetitPlanetRejectsMalformedChapters(string original, string replacement, string diagnostic)
    {
        var html = PetitPlanetPage(PetitPlanetRow("ALPHA")).Replace(original, replacement, StringComparison.Ordinal);
        Assert.Contains(diagnostic, Assert.Throws<InvalidDataException>(() => parser.Parse(html, PetitPlanet)).Message);
    }

    [Fact]
    public async Task ParsesCodesAndRewardsFromTheReferenceSnapshot()
    {
        var snapshot = parser.Parse(await ReadFixture("zzz-codes.html"), Zzz);

        var active = snapshot.Codes.Where(code => code.Sections == PromoCodeSection.Active).ToArray();
        Assert.Equal(
            ["3BRINGER1202", "INKSHIFT34", "LEVELUP34", "HOLLOWRUN34", "ZZZ34SUNBRINGER", "ZZZHSRCOLLAB", "ZENLESSGIFT"],
            active.Select(code => code.Code));
        Assert.Contains("alternative codes", snapshot.AlternativeCodesNote);
        Assert.Equal("(Asia Server)", active[0].Region);
        var polychrome = Assert.Single(active[0].Rewards);
        Assert.Equal("Polychrome ×120", polychrome.DisplayText);
        Assert.Equal(new Uri("https://img.game8.co/3893331/e6ee639872c119aa6895758f3a755d3b.png/show"), polychrome.ImageUrl);

        var livestream = Assert.Single(snapshot.Codes, code => code.Sections == PromoCodeSection.Livestream);
        Assert.Equal("SUNCHASER", livestream.Code);
        Assert.Equal(new DateTimeOffset(2026, 11, 22, 23, 59, 0, TimeSpan.FromHours(8)), livestream.ExpiresAt);
        Assert.Equal(TimeSpan.FromHours(8), livestream.ExpiresAt!.Value.Offset);
        Assert.Equal(new DateTimeOffset(2026, 11, 22, 15, 59, 0, TimeSpan.Zero), livestream.ExpiresAt.Value.ToUniversalTime());
        Assert.True(livestream.DeclaredExpired);
        Assert.False(livestream.IsActiveAt(new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero)));
        Assert.Equal(
            "SUNCHASER is the only code that was revealed during the Zenless Zone Zero 3.4 Livestream. " +
            "This code expired on November 22, 2026 at 11:59 PM (UTC+8).",
            livestream.Note);
        Assert.Equal(["Polychrome", "Senior Investigator Log", "W-Engine Energy Module", "Denny"],
            livestream.Rewards.Select(reward => reward.Name));
        Assert.Equal(30_000, livestream.Rewards[^1].Quantity);
    }

    [Fact]
    public async Task IgnoresExamplesAndCollectsArchiveKeysSeparately()
    {
        var reference = await ReadFixture("zzz-codes.html");
        var archive = await ReadFixture("zzz-expired-archive.html");
        var example = $"<h3>Version 1.0 Livestream Codes</h3><table>{TableHeader}{Row("EXAMPLE")}</table>";
        var articleEnd = reference.LastIndexOf("</div>", StringComparison.Ordinal);
        var archiveStart = archive.IndexOf("<h2", StringComparison.Ordinal);
        var archiveEnd = archive.LastIndexOf("</div>", StringComparison.Ordinal);
        var withUnrelatedSections = reference.Insert(articleEnd, example + archive[archiveStart..archiveEnd]);

        var snapshot = parser.Parse(withUnrelatedSections, Zzz);

        Assert.Equal(8, snapshot.Codes.Count);
        Assert.DoesNotContain(snapshot.Codes, code => code.Key is "EXAMPLE" or "HOLLOWRUN33");
        Assert.Equal("HOLLOWRUN33", Assert.Single(snapshot.ArchivedKeys));
        Assert.Throws<InvalidDataException>(() => parser.Parse(archive, Zzz));
    }

    [Fact]
    public void ArchiveReadsSharedRewardsRegionLabelsAndEscapedClosingTags()
    {
        const string archive = """
            <h2>Expired Codes</h2>
            <table><tr><th>Codes</th><th>Rewards</th></tr>
            <tr><td>ZZZ25MINA</td><td rowspan="2">Box</td></tr>
            <tr><td>ZZZ25ROWBY</td></tr>
            <tr><td><span>GENSHIN0928A</span><br><span>(Asia Only)</span></td><td>Box</td></tr>
            <tr><td>POMPOMPOWER/td&gt;</td><td>Box</td></tr></table>
            """;
        var snapshot = parser.Parse(PetitPlanetPage(PetitPlanetRow("LIVE"), archive: archive), PetitPlanet);
        Assert.Equal(["GENSHIN0928A", "POMPOMPOWER", "ZZZ25MINA", "ZZZ25ROWBY"], snapshot.ArchivedKeys.Order());
    }

    [Fact]
    public void PetitPlanetArchiveIgnoresUnrecognizedRowsAndUnrelatedTables()
    {
        const string archive = """
            <h2>Expired Petit Planet Codes</h2>
            <table><tr><th>Redeem Codes</th><th>Rewards</th></tr>
            <tr><td>8bptgjznwm8z</td><td>Box</td></tr>
            <tr><td colspan="2">EXAMPLE</td></tr></table>
            <h2>Other Guides</h2>
            <table><tr><th>Code</th><th>Rewards</th></tr><tr><td>IGNORE</td><td>Box</td></tr></table>
            """;
        var snapshot = parser.Parse(PetitPlanetPage(PetitPlanetRow("LIVE"), archive: archive), PetitPlanet);
        Assert.Equal("LIVE", Assert.Single(snapshot.Codes).Key);
        Assert.Equal("8BPTGJZNWM8Z", Assert.Single(snapshot.ArchivedKeys));
    }

    [Fact]
    public void ReadsReorderedColumnsAndKeepsOriginalSpelling()
    {
        const string active = """
            <tr><th> Rewards </th><th>5.12 Code</th></tr>
            <tr>
                <td>
                    <div class='align'><a href='460057'><img alt='Polychrome' src='data:image/gif;base64,AAAA' data-src='/items/poly.png'></a> x120</div>
                    <div class='align'><a>Denny</a> ×30,000</div>
                    <div class='align'><a href='/items/log'><img src='data:image/gif;base64,AAAA' alt='Ignored'>Log</a> x2</div>
                </td>
                <td><div><input class='a-clipboard__textInput' value='  Alpha  '></div>
                    (Asia&nbsp; Server) <br><a href='https://example.test/'>Redeem</a></td>
            </tr>
            """;

        var snapshot = parser.Parse(Page(activeRows: active), Zzz);

        var code = Assert.Single(snapshot.Codes, code => code.Sections == PromoCodeSection.Active);
        Assert.Equal("Alpha", code.Code);
        Assert.Equal("ALPHA", code.Key);
        Assert.Equal("(Asia Server)", code.Region);
        Assert.Collection(code.Rewards,
            reward =>
            {
                Assert.Equal("Polychrome ×120", reward.DisplayText);
                Assert.Equal(new Uri("https://game8.co/items/poly.png"), reward.ImageUrl);
            },
            reward =>
            {
                Assert.Equal("Denny ×30,000", reward.DisplayText);
                Assert.Null(reward.ImageUrl);
            },
            reward =>
            {
                Assert.Equal("Log ×2", reward.DisplayText);
                Assert.Null(reward.ImageUrl);
            });
    }

    [Fact]
    public void EvaluatesStreamExpiryAtReadTimeAndAssociatesNotesByCode()
    {
        const string expiredNote = "<p class='a-paragraph'><b>OLDSTREAM</b> has expired.</p>";
        var snapshot = parser.Parse(Page(streamRows: Row("STREAM") + Row("OLDSTREAM"),
            streamNotes: expiredNote + StreamNote), Zzz);

        var future = Assert.Single(snapshot.Codes, code => code.Key == "STREAM");
        var expired = Assert.Single(snapshot.Codes, code => code.Key == "OLDSTREAM");
        var deadline = new DateTimeOffset(2031, 4, 9, 13, 30, 0, TimeSpan.Zero);
        Assert.Equal(deadline, future.ExpiresAt);
        Assert.True(future.IsActiveAt(deadline.AddSeconds(-1)));
        Assert.False(future.IsActiveAt(deadline));
        Assert.Equal("STREAM expires on April 9, 2031 at 9:30 PM (UTC+8).", future.Note);
        Assert.Equal("OLDSTREAM has expired.", expired.Note);
        Assert.Null(expired.ExpiresAt);
        Assert.False(expired.IsActiveAt(deadline));
    }

    [Fact]
    public void EarlyRevocationOverridesTheAnnouncedDeadline()
    {
        const string revoked = "<p class='a-paragraph'><b>STREAM</b> is no longer redeemable.</p>";
        var snapshot = parser.Parse(Page(streamNotes: StreamNote + revoked), Zzz);
        var code = Assert.Single(snapshot.Codes, item => item.Key == "STREAM");

        Assert.True(code.DeclaredExpired);
        Assert.False(code.IsActiveAt(code.ExpiresAt!.Value.AddHours(-1)));
    }

    [Fact]
    public void MergesRepeatedRowsAndUsesStreamExpiryForTheSameCode()
    {
        var active = TableHeader + Row("Stream") + Row("STREAM");
        const string note = "<p class='a-paragraph'><b>sTrEaM</b> is no longer redeemable.</p>";

        var snapshot = parser.Parse(Page(activeRows: active, streamNotes: note), Zzz);

        var code = Assert.Single(snapshot.Codes);
        Assert.Equal("Stream", code.Code);
        Assert.Equal("STREAM", code.Key);
        Assert.Equal(PromoCodeSection.Active | PromoCodeSection.Livestream, code.Sections);
        Assert.False(code.IsActiveAt(DateTimeOffset.UnixEpoch));
    }

    [Fact]
    public void RejectsContradictoryDeadlines()
    {
        var laterNote = StreamNote.Replace("April 9", "April 10", StringComparison.Ordinal);

        var error = Assert.Throws<InvalidDataException>(() =>
            parser.Parse(Page(streamNotes: StreamNote + laterNote), Zzz));

        Assert.Contains("contradictory expiry times for STREAM", error.Message);
    }

    [Fact]
    public void DoesNotUseTheLivestreamDateAsTheExpiryDate()
    {
        const string note = """
            <p class="a-paragraph"><b>STREAM</b> was revealed on <b>April 9, 2031</b>
            at <b>9:30 PM (UTC+8)</b>. This code has expired.</p>
            """;

        var code = Assert.Single(parser.Parse(Page(streamNotes: note), Zzz).Codes, code => code.Key == "STREAM");

        Assert.Null(code.ExpiresAt);
        Assert.False(code.IsActiveAt(DateTimeOffset.UnixEpoch));
    }

    [Fact]
    public void RejectsContradictoryRewardsForADuplicate()
    {
        var active = TableHeader + Row("STREAM", 60);
        var error = Assert.Throws<InvalidDataException>(() => parser.Parse(Page(activeRows: active), Zzz));

        Assert.Contains("contradictory rewards for STREAM", error.Message);
    }

    [Fact]
    public void RejectsContradictoryRegionsForADuplicate()
    {
        var rows = TableHeader + Row("ALPHA", region: "(Asia Server)") + Row("ALPHA", region: "(Europe Server)");

        var error = Assert.Throws<InvalidDataException>(() => parser.Parse(Page(activeRows: rows), Zzz));

        Assert.Contains("contradictory regions for ALPHA", error.Message);
    }

    [Theory]
    [InlineData("  ", "HTML is empty")]
    [InlineData("<html><title>Security check</title><p>Please wait</p></html>", "one article")]
    public void RejectsNonArticleHtml(string html, string diagnostic)
    {
        var error = Assert.Throws<InvalidDataException>(() => parser.Parse(html, Zzz));

        Assert.Contains(diagnostic, error.Message);
    }

    [Theory]
    [InlineData("Version 5.12 Livestream Codes", "Version 5.12", "heading for livestream codes")]
    [InlineData("All ZZZ Codes for 5.12 April 2031", "Related Guides", "heading for all active codes")]
    [InlineData(RedemptionHeading, "", "livestream chapter boundary")]
    [InlineData(StreamNote, "", "no livestream explanation for STREAM")]
    [InlineData("UTC+8", "a local timezone", "unreadable expiry time for STREAM")]
    public void RejectsIncompleteOrUnrecognizedSections(string original, string replacement, string diagnostic)
    {
        var html = Page().Replace(original, replacement, StringComparison.Ordinal);

        var error = Assert.Throws<InvalidDataException>(() => parser.Parse(html, Zzz));

        Assert.Contains(diagnostic, error.Message);
    }

    [Theory]
    [InlineData("<tr><td>UNKNOWN</td><td>Polychrome x120</td></tr>", "clipboard input")]
    [InlineData("<tr><td><input class='a-clipboard__textInput' value='UNKNOWN'></td>", "one cell per column")]
    [InlineData("<tr><td><input class='a-clipboard__textInput' value='UNKNOWN'></td><td><div class='align'><a href='/items/poly'>Polychrome</a></div></td></tr>", "positive quantity")]
    public void RejectsAnInvalidRowAfterRecognizedRows(string row, string diagnostic)
    {
        var html = Page(activeRows: TableHeader + Row("ALPHA") + row);

        var error = Assert.Throws<InvalidDataException>(() => parser.Parse(html, Zzz));

        Assert.Contains("Active table row 2", error.Message);
        Assert.Contains(diagnostic, error.Message);
    }

    [Fact]
    public void RejectsAHeaderOnlyTableWithoutAVerifiedEmptyMarker()
    {
        var error = Assert.Throws<InvalidDataException>(() => parser.Parse(Page(activeRows: TableHeader), Zzz));

        Assert.Contains("no code rows or verified empty marker", error.Message);
    }

    private static string Page(string? activeRows = null, string? streamRows = null, string streamNotes = StreamNote) => $"""
        <!doctype html>
        <div class="archive-style-wrapper">
            <h2>Active Zenless Zone Zero Codes (April 2031)</h2>
            <h3>All ZZZ Codes for 5.12 April 2031</h3>
            <table>{activeRows ?? TableHeader + Row("ALPHA")}</table>
            <h2>All ZZZ 5.12 Codes</h2>
            <h3>Version 5.12 Livestream Codes</h3>
            <table>{TableHeader}{streamRows ?? Row("STREAM")}</table>
            {streamNotes}
            {RedemptionHeading}
        </div>
        """;

    private static string Row(string code, int reward = 120, string? region = null) => $"""
        <tr><td><input class="a-clipboard__textInput" value="{code}">{region}</td>
            <td><div class="align"><a href="/items/poly">Polychrome</a> x{reward}</div></td></tr>
        """;

    private static string PetitPlanetPage(string rows, string livestream = "", string archive = "") => $"""
        <div class="archive-style-wrapper">
            <h2>Petit Planet Codes</h2>
            <h3>All Active Redeem Codes</h3>
            <table><tr><th>Redeem Codes</th><th>Rewards</th></tr>{rows}</table>
            <h4>Complete Events for More Freebies</h4>
            <table><tr><td>Event</td></tr></table>
            {livestream}
            {PetitPlanetChapterEnd}
            {archive}
        </div>
        """;

    private static string PetitPlanetRow(string code, string date = "") => $"""
        <tr>
            <td><input class='a-clipboard__textInput' value='{code}'><a href='/redeem'>Redeem</a>{date}</td>
            <td><div class='align'><a href='/items/box'><img alt='Game - Box' data-src='/box.png'>Box</a> ×2</div></td>
        </tr>
        """;

    private static void AssertPetitPlanetCode(PromoCode code, string? dateAdded, params string[] rewards)
    {
        Assert.Equal(dateAdded, code.SourceDateAdded);
        Assert.Equal(rewards, code.Rewards.Select(reward => reward.DisplayText));
    }

    private static Task<string> ReadFixture(string name) =>
        File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Game8", name),
            TestContext.Current.CancellationToken);

    [Fact]
    public void RejectsExcessiveCodeLengthAndRowCount()
    {
        Assert.Throws<InvalidDataException>(() => parser.Parse(PetitPlanetPage(PetitPlanetRow(new string('A', 129))), PetitPlanet));
        var rows = string.Concat(Enumerable.Range(1, 501).Select(i => PetitPlanetRow($"CODE{i}")));
        Assert.Throws<InvalidDataException>(() => parser.Parse(PetitPlanetPage(rows), PetitPlanet));
    }
}
