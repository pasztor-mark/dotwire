using Dotwire.Configuration;

namespace Dotwire.Nats;

public sealed class PublishFailureLog(ILogger<PublishFailureLog> logger, TimeProvider time)
{
    private readonly LogThrottle _throttle = new(1, TimeSpan.FromSeconds(10));

    public void Failed(Guid roomId, Exception ex, bool injected)
    {
        if (_throttle.Record(time.GetUtcNow(), 0) is { } counts)
            logger.LogError(
                "{Count} JetStream publishes failed in the last 10 s; latest for room {RoomId} ({Kind}): {ErrorType}: {Error}",
                counts[0], roomId, injected ? "inject" : "send", ex.GetType().Name, ex.Message);
    }
}
