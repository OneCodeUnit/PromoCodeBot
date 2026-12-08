using AngleSharp.Html.Parser;
using PromoCodeBot.Catalog;
using PromoCodeBot.Game8;

namespace PromoCodeBot.Tests;

public sealed class Game8PageParserTests
{
    private const string TableHeader = "<tr><th>Code</th><th>Rewards</th></tr>";
    private const string RedemptionHeading = "<h2>How to Redeem Codes</h2>";
    private const string StreamNote = "<p class='a-paragraph'><b>STREAM</b> expires on <b>April 9, 2031</b> at <b>9:30 PM (UTC+8)</b>.</p>";
    private static readonly Uri ArticleUrl = PromoCodePair.ZenlessZoneZeroGame8.SourceUrl;
    private readonly Game8PageParser parser = new();

    [Fact]
    public async Task PetitPlanetFixtureContainsTheCompleteActiveCodesTable()
    {
        using var document = new HtmlParser().ParseDocument(await ReadFixture("petit-planet-codes.html"));
        var article = Assert.Single(document.QuerySelectorAll(".archive-style-wrapper"));
        Assert.Equal(["Petit Planet Codes", "All Active Redeem Codes", "Complete Events for More Freebies", "How to Redeem Petit Planet Codes"],
            article.QuerySelectorAll("h2, h3, h4").Select(heading => heading.TextContent));
        var tables = article.QuerySelectorAll("table");
        Assert.Equal(2, tables.Length);
        Assert.Equal(["Redeem Codes", "Rewards"], tables[0].QuerySelectorAll("th").Select(header => header.TextContent));
        Assert.Equal(15, tables[0].QuerySelectorAll("tr").Length);
        Assert.Equal(
            ["PTPL1204LIFE3", "PTPL1204PLANET", "PTPL1204GA", "PTPL1204MIRALA", "PTPL1204LOOPY", "PTPL1204WINX",
                "PTPL1204LIFESIM", "PTPL1204SMURFS", "PTPL1204MUFFIN", "PTPL1204CHIITAN", "EB6BZW2FK4YV",
                "PTPL1204COZY", "CUPTPL1204", "PTPL1204"],
            tables[0].QuerySelectorAll("input.a-clipboard__textInput").Select(input => input.GetAttribute("value")));
    }

    [Fact]
    public async Task ParsesCodesAndRewardsFromTheReferenceSnapshot()
    {
        var snapshot = parser.Parse(await ReadFixture("zzz-codes.html"), ArticleUrl);

        var active = snapshot.Codes.Where(code => code.Sections == PromoCodeSection.Active).ToArray();
        Assert.Equal(
            ["3BRINGER1202", "INKSHIFT34", "LEVELUP34", "HOLLOWRUN34", "ZZZ34SUNBRINGER", "ZZZHSRCOLLAB", "ZENLESSGIFT"],
            active.Select(code => code.Code));
        Assert.Contains("alternative codes", snapshot.AlternativeCodesNote);
        Assert.Equal("(Asia Server)", active[0].Region);
        var polychrome = Assert.Single(active[0].Rewards);
        Assert.Equal("Polychrome ×120", polychrome.DisplayText);
        Assert.Equal(new Uri("https://game8.co/games/Zenless-Zone-Zero/archives/460057"), polychrome.Url);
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
    public async Task IgnoresHeadingsAndTablesInInstructionsAndArchive()
    {
        var reference = await ReadFixture("zzz-codes.html");
        var archive = await ReadFixture("zzz-expired-archive.html");
        var example = $"<h3>Version 1.0 Livestream Codes</h3><table>{TableHeader}{Row("EXAMPLE")}</table>";
        var articleEnd = reference.LastIndexOf("</div>", StringComparison.Ordinal);
        var archiveStart = archive.IndexOf("<h2", StringComparison.Ordinal);
        var archiveEnd = archive.LastIndexOf("</div>", StringComparison.Ordinal);
        var withUnrelatedSections = reference.Insert(articleEnd, example + archive[archiveStart..archiveEnd]);

        var snapshot = parser.Parse(withUnrelatedSections, ArticleUrl);

        Assert.Equal(8, snapshot.Codes.Count);
        Assert.DoesNotContain(snapshot.Codes, code => code.Key is "EXAMPLE" or "HOLLOWRUN33");
        Assert.Throws<InvalidDataException>(() => parser.Parse(archive, ArticleUrl));
    }

    [Fact]
    public void ReadsReorderedColumnsAndKeepsOriginalSpelling()
    {
        const string active = """
            <tr><th> Rewards </th><th>5.12 Code</th></tr>
            <tr>
                <td>
                    <div class='align'><a href='460057'><img alt='Polychrome' src='data:image/gif;base64,AAAA' data-src='/items/poly.png'></a> x120</div>
                    <div class='align'><a href='/items/denny'>Denny</a> ×30,000</div>
                    <div class='align'><a href='/items/log'><img src='data:image/gif;base64,AAAA' alt='Ignored'>Log</a> x2</div>
                </td>
                <td><div><input class='a-clipboard__textInput' value='  Alpha  '></div>
                    (Asia&nbsp; Server) <br><a href='https://example.test/'>Redeem</a></td>
            </tr>
            """;

        var snapshot = parser.Parse(Page(activeRows: active), ArticleUrl);

        var code = Assert.Single(snapshot.Codes, code => code.Sections == PromoCodeSection.Active);
        Assert.Equal("Alpha", code.Code);
        Assert.Equal("ALPHA", code.Key);
        Assert.Equal("(Asia Server)", code.Region);
        Assert.Collection(code.Rewards,
            reward =>
            {
                Assert.Equal("Polychrome ×120", reward.DisplayText);
                Assert.Equal(new Uri("https://game8.co/games/Zenless-Zone-Zero/archives/460057"), reward.Url);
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
            streamNotes: expiredNote + StreamNote), ArticleUrl);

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
        var snapshot = parser.Parse(Page(streamNotes: StreamNote + revoked), ArticleUrl);
        var code = Assert.Single(snapshot.Codes, item => item.Key == "STREAM");

        Assert.True(code.DeclaredExpired);
        Assert.False(code.IsActiveAt(code.ExpiresAt!.Value.AddHours(-1)));
    }

    [Fact]
    public void MergesRepeatedRowsAndUsesStreamExpiryForTheSameCode()
    {
        var active = TableHeader + Row("Stream") + Row("STREAM");
        const string note = "<p class='a-paragraph'><b>sTrEaM</b> is no longer redeemable.</p>";

        var snapshot = parser.Parse(Page(activeRows: active, streamNotes: note), ArticleUrl);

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
            parser.Parse(Page(streamNotes: StreamNote + laterNote), ArticleUrl));

        Assert.Contains("contradictory expiry times for STREAM", error.Message);
    }

    [Fact]
    public void DoesNotUseTheLivestreamDateAsTheExpiryDate()
    {
        const string note = """
            <p class="a-paragraph"><b>STREAM</b> was revealed on <b>April 9, 2031</b>
            at <b>9:30 PM (UTC+8)</b>. This code has expired.</p>
            """;

        var code = Assert.Single(parser.Parse(Page(streamNotes: note), ArticleUrl).Codes, code => code.Key == "STREAM");

        Assert.Null(code.ExpiresAt);
        Assert.False(code.IsActiveAt(DateTimeOffset.UnixEpoch));
    }

    [Fact]
    public void RejectsContradictoryRewardsForADuplicate()
    {
        var active = TableHeader + Row("STREAM", 60);
        var error = Assert.Throws<InvalidDataException>(() => parser.Parse(Page(activeRows: active), ArticleUrl));

        Assert.Contains("contradictory rewards for STREAM", error.Message);
    }

    [Theory]
    [InlineData("", "HTML is empty")]
    [InlineData("  ", "HTML is empty")]
    [InlineData("<html><title>Security check</title><p>Please wait</p></html>", "one article")]
    public void RejectsNonArticleHtml(string html, string diagnostic)
    {
        var error = Assert.Throws<InvalidDataException>(() => parser.Parse(html, ArticleUrl));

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

        var error = Assert.Throws<InvalidDataException>(() => parser.Parse(html, ArticleUrl));

        Assert.Contains(diagnostic, error.Message);
    }

    [Theory]
    [InlineData("<tr><td>UNKNOWN</td><td>Polychrome x120</td></tr>", "clipboard input")]
    [InlineData("<tr><td><input class='a-clipboard__textInput' value='UNKNOWN'></td>", "one cell per column")]
    [InlineData("<tr><td><input class='a-clipboard__textInput' value='UNKNOWN'></td><td><div class='align'><a href='/items/poly'>Polychrome</a></div></td></tr>", "positive quantity")]
    public void RejectsAnInvalidRowAfterRecognizedRows(string row, string diagnostic)
    {
        var html = Page(activeRows: TableHeader + Row("ALPHA") + row);

        var error = Assert.Throws<InvalidDataException>(() => parser.Parse(html, ArticleUrl));

        Assert.Contains("Active table row 2", error.Message);
        Assert.Contains(diagnostic, error.Message);
    }

    [Fact]
    public void RejectsAHeaderOnlyTableWithoutAVerifiedEmptyMarker()
    {
        var error = Assert.Throws<InvalidDataException>(() => parser.Parse(Page(activeRows: TableHeader), ArticleUrl));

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

    private static string Row(string code, int reward = 120) => $"""
        <tr><td><input class="a-clipboard__textInput" value="{code}"></td>
            <td><div class="align"><a href="/items/poly">Polychrome</a> x{reward}</div></td></tr>
        """;

    private static Task<string> ReadFixture(string name) =>
        File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Game8", name),
            TestContext.Current.CancellationToken);
}
