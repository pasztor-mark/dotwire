using Dotwire.Configuration;
using Xunit;

namespace dotwire.Tests;

public class PublishRulesTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    [InlineData(4999)]
    public void Validate_AcceptsTheRange(int value) =>
        PublishRules.Validate(new NatsOptions { Publish = new PublishSection { LatencyTargetMs = value } });

    [Theory]
    [InlineData(-1)]
    [InlineData(5000)]
    public void Validate_RefusesOutOfRange(int value)
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            PublishRules.Validate(new NatsOptions { Publish = new PublishSection { LatencyTargetMs = value } }));
        Assert.Equal($"Nats:Publish:LatencyTargetMs must be between 0 and 4999 (0 turns the publish gate off); got {value}.", ex.Message);
    }
}
