using PromoCodeBot.Catalog;

namespace PromoCodeBot.Tests;

public sealed class FallbackSourceTests
{
    internal static string Prydwen(string url, params string[] codes) =>
        $"""
        <link rel="canonical" href="{url}">
        <div id="active-code-list">
        {string.Concat(codes.Select(Card))}
        </div>
        <div id="program-code-list">
          <article class="code-card is-expired" data-state="expired"></article>
        </div>
        <div id="expired-code-list">{Card("OLD")}</div>
        """;

    private static string Card(string code) =>
        $"""
        <article class="code-card" data-code="{code}" data-code-group="general"
                 data-expires-at="2026-12-24T04:00:00Z" data-manually-expired="false" data-state="active">
          <div class="code-card-heading"><h3><code>{code}</code></h3></div>
          <p class="code-rewards">
            <span class="code-reward"><span>Mora <strong>×20,000</strong></span></span>
            <span class="code-reward"><span>Hero’s Wit <strong>×2</strong></span></span>
          </p>
        </article>
        """;

    [Theory]
    [InlineData(GameId.ZenlessZoneZero, "zenless")]
    [InlineData(GameId.HonkaiStarRail, "star-rail")]
    [InlineData(GameId.GenshinImpact, "genshin-impact")]
    public void ReadsOnlyActiveCardsForTheRequestedGame(GameId game, string path)
    {
        var pair = FallbackSource.For(PromoCodePair.ZenlessZoneZeroGame8 with { Game = game })!;
        var url = $"https://www.prydwen.gg/{path}/codes";
        Assert.Equal(new Uri(url), pair.SourceUrl);
        var snapshot = FallbackSource.Parse(Prydwen(url, "MixedCase"), pair);
        Assert.Equal("OLD", Assert.Single(snapshot.ArchivedKeys));
        var code = Assert.Single(snapshot.Codes);
        Assert.Equal("MixedCase", code.Code);
        Assert.Equal("MIXEDCASE", code.Key);
        Assert.Equal(new DateTimeOffset(2026, 12, 24, 4, 0, 0, TimeSpan.Zero), code.ExpiresAt);
        Assert.Equal(20000, code.Rewards[0].Quantity);
        Assert.Equal("Hero's Wit", code.Rewards[1].Name);
        Assert.Throws<InvalidDataException>(() => FallbackSource.Parse(Prydwen(url, "ABC", "abc"), pair));
        Assert.Throws<InvalidDataException>(() => FallbackSource.Parse(Prydwen(url + "/other", "ABC"), pair));
        Assert.Throws<InvalidDataException>(() => FallbackSource.Parse(Prydwen(url), pair));
    }

    [Fact]
    public void RejectsOversizedFallbackCatalog()
    {
        var pair = FallbackSource.For(PromoCodePair.ZenlessZoneZeroGame8)!;
        var codes = Enumerable.Range(1, 501).Select(index => $"CODE{index}").ToArray();
        var error = Assert.Throws<InvalidDataException>(() => FallbackSource.Parse(Prydwen(pair.SourceUrl.AbsoluteUri, codes), pair));
        Assert.Contains("delivery budget", error.Message);
    }

    [Fact]
    public void PetitHubUsesExplicitOffsetAndSeparatesTheArchive()
    {
        var pair = FallbackSource.For(PromoCodePair.PetitPlanetGame8)!;
        const string html = """
            <link rel="canonical" href="https://petithub.ru/promocodes/">
            <section class="promo-group"><h3 class="group-title">Активные</h3>
              <div class="promo-card" data-expiry="2027-01-03T05:00:00+03:00">
                <div class="promo-code">PTPL1204</div>
                <div class="promo-reward"><img alt=""><span>х10 чудесный морской рожок</span></div>
              </div>
            </section>
            <section class="promo-group expired-group">
              <div class="promo-card"></div>
              <div class="promo-card"><div class="promo-code">8BPTGJZNWM8Z</div></div>
            </section>
            """;
        var snapshot = FallbackSource.Parse(html, pair);
        Assert.Equal("8BPTGJZNWM8Z", Assert.Single(snapshot.ArchivedKeys));
        var code = Assert.Single(snapshot.Codes);
        Assert.Equal("PTPL1204", code.Code);
        Assert.Equal(new DateTimeOffset(2027, 1, 3, 2, 0, 0, TimeSpan.Zero), code.ExpiresAt);
        Assert.Equal(10, Assert.Single(code.Rewards).Quantity);
        Assert.Throws<InvalidDataException>(() => FallbackSource.Parse(html.Replace("х10", "х?"), pair));
        Assert.Throws<InvalidDataException>(() => FallbackSource.Parse(html.Replace("2027", "bad"), pair));
        Assert.Throws<InvalidDataException>(() => FallbackSource.Parse(html.Replace("+03:00", ""), pair));
    }
}
