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

        Assert.Equal($"https://zenless.hoyoverse.com/redemption?code={escapedCode}", url.AbsoluteUri);
    }
}
