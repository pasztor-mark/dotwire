using Dotwire.Auth;
using Xunit;

namespace dotwire.Tests;

public class VerifiedSignatureCacheTests
{
    [Fact]
    public void ExpiredEntry_IsNotServed()
    {
        var cache = new VerifiedSignatureCache(10);
        cache.Add("a", now: 0, ttl: 10);

        Assert.True(cache.Contains("a", 9));
        Assert.False(cache.Contains("a", 10));
        Assert.False(cache.Contains("missing", 0));
    }

    [Fact]
    public void WhenFull_EvictsExpiredEntries_AndKeepsEveryLiveOne()
    {
        var cache = new VerifiedSignatureCache(10);
        for (var i = 0; i < 5; i++)
            cache.Add($"old-{i}", now: 0, ttl: 10);
        for (var i = 0; i < 5; i++)
            cache.Add($"live-{i}", now: 5, ttl: 100);

        cache.Add("new", now: 20, ttl: 100);

        Assert.Equal(6, cache.Count);
        Assert.True(cache.Contains("new", 20));
        for (var i = 0; i < 5; i++)
            Assert.True(cache.Contains($"live-{i}", 20));
    }

    [Fact]
    public void WhenFullOfLiveEntries_StaysBounded_AndKeepsMostOfThem()
    {
        var cache = new VerifiedSignatureCache(100);
        for (var i = 0; i < 100; i++)
            cache.Add($"live-{i}", now: 0, ttl: 1000);

        cache.Add("new", 1, 1000);

        Assert.Equal(91, cache.Count);
        Assert.True(cache.Contains("new", 1));
        Assert.Equal(90, Enumerable.Range(0, 100).Count(i => cache.Contains($"live-{i}", 1)));

        for (var i = 0; i < 1000; i++)
        {
            cache.Add($"more-{i}", 2, 1000);
            Assert.InRange(cache.Count, 90, 100);
        }
    }

    [Fact]
    public async Task ConcurrentAdds_NeverGrowPastCapacityPlusWriters()
    {
        var cache = new VerifiedSignatureCache(1000);
        var largest = 0;

        await Task.WhenAll(Enumerable.Range(0, 8).Select(t => Task.Run(() =>
        {
            for (var i = 0; i < 20_000; i++)
            {
                cache.Add($"{t}-{i}", 0, 1_000_000);
                var count = cache.Count;
                int seen;
                while (count > (seen = Volatile.Read(ref largest)) && Interlocked.CompareExchange(ref largest, count, seen) != seen)
                {
                }
            }
        }, TestContext.Current.CancellationToken)));

        Assert.InRange(largest, 900, 1008);
    }
}
