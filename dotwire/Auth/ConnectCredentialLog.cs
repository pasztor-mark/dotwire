namespace Dotwire.Auth;

public sealed class ConnectCredentialLog(ILogger<ConnectCredentialLog> logger, TimeProvider time)
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(60);

    private readonly Throttle _refused = new(1);
    private readonly Throttle _accepted = new(1);
    private readonly Throttle _ticketRefused = new(4);

    public void TokenRefused()
    {
        if (_refused.Record(time.GetUtcNow(), 0) is { } counts)
            logger.LogWarning(
                "{Count} connections were refused in the last minute because they sent an access token instead of a connect ticket. Upgrade the clients (UPGRADING.md, v0.7.2) or set Auth:AllowTokenConnects=true until you can.",
                counts[0]);
    }

    public void TokenAccepted()
    {
        if (_accepted.Record(time.GetUtcNow(), 0) is { } counts)
            logger.LogWarning(
                "{Count} connections in the last minute authenticated with an access token instead of a connect ticket. This is deprecated and is removed in v0.8.0. Upgrade the clients (UPGRADING.md, v0.7.2), then set Auth:AllowTokenConnects=false.",
                counts[0]);
    }

    public void TicketRefused(ConnectCredentialOutcome outcome)
    {
        var slot = outcome switch
        {
            ConnectCredentialOutcome.TicketInvalid => 0,
            ConnectCredentialOutcome.TicketExpired => 1,
            ConnectCredentialOutcome.TicketReplayed => 2,
            ConnectCredentialOutcome.TicketStoreFull => 3,
            _ => throw new ArgumentOutOfRangeException(nameof(outcome)),
        };
        if (_ticketRefused.Record(time.GetUtcNow(), slot) is { } counts)
            logger.LogWarning(
                "{Count} connections were refused in the last minute because their connect ticket was not accepted: {Invalid} invalid, {Expired} expired, {Replayed} replayed, {StoreFull} refused because the used-ticket store was full. Invalid tickets on multinode usually mean Auth:TicketSecret differs between gateways.",
                counts[0] + counts[1] + counts[2] + counts[3], counts[0], counts[1], counts[2], counts[3]);
    }

    private sealed class Throttle(int slots)
    {
        private readonly Lock _gate = new();
        private readonly long[] _counts = new long[slots];
        private DateTimeOffset? _windowStart;

        public long[]? Record(DateTimeOffset now, int slot)
        {
            lock (_gate)
            {
                _counts[slot]++;
                if (_windowStart is { } start && now - start < Window)
                    return null;
                var counts = (long[])_counts.Clone();
                Array.Clear(_counts);
                _windowStart = now;
                return counts;
            }
        }
    }
}
