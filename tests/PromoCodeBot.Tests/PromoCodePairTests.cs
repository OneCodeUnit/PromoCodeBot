using PromoCodeBot.Catalog;

namespace PromoCodeBot.Tests;

public sealed class PromoCodePairTests
{
    [Theory]
    [InlineData("3BRINGER1202", "3BRINGER1202")]
    [InlineData("CODE&name=VALUE#", "CODE%26name%3DVALUE%23")]
    public void RedemptionUrlEscapesTheCode(string code, string escapedCode)
    {
        var url = PromoCodePair.ZenlessZoneZeroGame8.GetRedemptionUrl(code);

        Assert.Equal($"https://zenless.hoyoverse.com/redemption?code={escapedCode}&lang=ru-ru", url.AbsoluteUri);
    }

    [Theory]
    [InlineData("zzz-game8", "Zenless-Zone-Zero/archives/435683", "zenless.hoyoverse.com/redemption")]
    [InlineData("petit-planet-game8", "Petit-Planet/archives/636577", "planet.hoyoverse.com/ru-ru/redeem")]
    [InlineData("genshin-impact-game8", "Genshin-Impact/archives/304759", "genshin.hoyoverse.com/ru/gift")]
    [InlineData("honkai-star-rail-game8", "Honkai-Star-Rail/archives/410296", "hsr.hoyoverse.com/gift")]
    public void ArticleAndRedemptionBelongToGame(string id, string article, string redemption)
    {
        PromoCodePair[] pairs = [PromoCodePair.ZenlessZoneZeroGame8, PromoCodePair.PetitPlanetGame8,
            PromoCodePair.GenshinImpactGame8, PromoCodePair.HonkaiStarRailGame8];
        var pair = Assert.Single(pairs, candidate => candidate.Id == id);
        Assert.Equal("game8", pair.SourceId);
        Assert.Equal($"https://game8.co/games/{article}", pair.SourceUrl.AbsoluteUri);
        Assert.StartsWith($"https://{redemption}?code=PTPL1204%26test", pair.GetRedemptionUrl("PTPL1204&test").AbsoluteUri);
    }
}
