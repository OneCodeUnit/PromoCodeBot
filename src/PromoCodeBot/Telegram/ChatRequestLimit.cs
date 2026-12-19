namespace PromoCodeBot.Telegram;

// Окно общее по времени, счётчик индивидуален для каждого чата.
internal sealed class ChatRequestLimit(TimeProvider clock)
{
    private readonly Dictionary<long, int> counts = [];
    private long start = clock.GetTimestamp();

    internal bool Allow(long chat)
    {
        lock (counts)
        {
            if (clock.GetElapsedTime(start) >= TimeSpan.FromSeconds(5))
            {
                counts.Clear();
                start = clock.GetTimestamp();
            }

            var count = counts.GetValueOrDefault(chat);
            if (count >= 10)
            {
                return false;
            }

            counts[chat] = count + 1;
            return true;
        }
    }
}
