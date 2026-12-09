using Dotwire.Readiness;
using Xunit;

namespace dotwire.Tests;

public class ReadinessStateTests
{
    private static readonly ReadinessResult Pass = new("postgres-read", null);
    private static readonly ReadinessResult Fail = new("postgres-read", "TimeoutException");

    private static (ReadinessState State, ManualTimeProvider) New()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        return (new ReadinessState(time), time);
    }

    [Fact]
    public void NotReady_BeforeFirstRound()
    {
        var (state, _) = New();

        Assert.False(state.IsReady);
    }

    [Fact]
    public void Ready_AfterAllChecksPass()
    {
        var (state, _) = New();

        state.Record([Pass]);

        Assert.True(state.IsReady);
    }

    [Fact]
    public void NotReady_WhenAnyCheckFails()
    {
        var (state, _) = New();

        state.Record([Pass, Fail]);

        Assert.False(state.IsReady);
    }

    [Fact]
    public void NotReady_WhenNewestRoundIsOlderThanSixSeconds()
    {
        var (state, time) = New();
        state.Record([Pass]);

        time.Advance(TimeSpan.FromSeconds(6));
        Assert.True(state.IsReady);

        time.Advance(TimeSpan.FromTicks(1));
        Assert.False(state.IsReady);
    }

    [Fact]
    public void NotReady_WhileDraining()
    {
        var (state, _) = New();
        state.Record([Pass]);

        state.BeginDraining();

        Assert.False(state.IsReady);
    }
}