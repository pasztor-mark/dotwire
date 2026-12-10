namespace Dotwire.Configuration;

public static class PublishRules
{
    public static void Validate(NatsOptions options)
    {
        var value = options.Publish.LatencyTargetMs;
        if (value < 0 || value > 4999)
            throw new InvalidOperationException(
                $"Nats:Publish:LatencyTargetMs must be between 0 and 4999 (0 turns the publish gate off); got {value}.");
    }
}
