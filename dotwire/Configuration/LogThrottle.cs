namespace Dotwire.Configuration;

public sealed class LogThrottle(int slots, TimeSpan window)
{
    private readonly Lock _gate = new();
    private readonly long[] _counts = new long[slots];
    private DateTimeOffset? _windowStart;

    public long[]? Record(DateTimeOffset now, int slot)
    {
        lock (_gate)
        {
            _counts[slot]++;
            if (_windowStart is { } start && now - start < window)
                return null;
            var counts = (long[])_counts.Clone();
            Array.Clear(_counts);
            _windowStart = now;
            return counts;
        }
    }
}
