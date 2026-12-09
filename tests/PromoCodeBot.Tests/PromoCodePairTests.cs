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

    [Fact]
    public void PetitPlanetUsesItsOwnGame8ArticleAndRedemptionPage()
    {
        var pair = PromoCodePair.PetitPlanetGame8;

        Assert.Equal("petit-planet-game8", pair.Id);
        Assert.Equal("game8", pair.SourceId);
        Assert.Equal("https://game8.co/games/Petit-Planet/archives/636577", pair.SourceUrl.AbsoluteUri);
        Assert.Equal("https://planet.hoyoverse.com/ru-ru/redeem?code=PTPL1204%26test",
            pair.GetRedemptionUrl("PTPL1204&test").AbsoluteUri);
    }
}
