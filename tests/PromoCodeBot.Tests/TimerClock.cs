using System.Threading.Channels;

namespace PromoCodeBot.Tests;

internal sealed class TimerClock(DateTimeOffset now) : TimeProvider
{
    public Channel<TestTimer> Timers { get; } = Channel.CreateUnbounded<TestTimer>();
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Now.UtcTicks;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new TestTimer(callback, state, dueTime);
        Timers.Writer.TryWrite(timer);
        return timer;
    }

    public sealed class TestTimer(TimerCallback callback, object? state, TimeSpan dueAfter) : ITimer
    {
        public TimeSpan DueAfter { get; } = dueAfter;
        public void Fire() => callback(state);
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
