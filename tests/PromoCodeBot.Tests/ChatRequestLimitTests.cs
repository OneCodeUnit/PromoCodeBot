using PromoCodeBot.Telegram;

namespace PromoCodeBot.Tests;

public sealed class ChatRequestLimitTests
{
    [Fact]
    public void BurstIsLimitedOnlyForItsChatAndWindow()
    {
        var clock = new TimerClock(DateTimeOffset.UnixEpoch);
        var limit = new ChatRequestLimit(clock);
        for (var index = 0; index < 10; index++)
        {
            Assert.True(limit.Allow(1));
        }

        Assert.False(limit.Allow(1));
        Assert.True(limit.Allow(2));
        clock.Now = clock.Now.AddSeconds(5);
        Assert.True(limit.Allow(1));
    }
}
