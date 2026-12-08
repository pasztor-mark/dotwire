using Dotwire.Auth;
using Dotwire.Configuration;
using Microsoft.Extensions.Options;
using Xunit;

namespace dotwire.Tests;

public class RoomAccessCheckTests
{
    private static readonly Guid Room = Guid.NewGuid();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RoomAccessCheck Check(FakeAccessStore store) => new(store, TestMetrics.Create().Metrics, null, null);

    [Theory]
    [InlineData("member", true, "member", true)]
    [InlineData("member", true, "admin", false)]
    [InlineData("auditor", true, "member", false)]
    [InlineData("member", false, "member", false)]
    [InlineData(null, false, "member", false)]
    public async Task Decision_NeedsMembershipAndTheClaimedRole(string? storedRole, bool member, string claimed, bool allowed)
    {
        var store = new FakeAccessStore();
        if (storedRole is not null)
            store.Roles["u1"] = storedRole;
        if (member)
            store.Members[(Room, "u1")] = true;

        Assert.Equal(allowed, await Check(store).IsAllowedAsync(Room, "u1", claimed, Ct));
    }

    [Fact]
    public async Task WithoutACache_EveryCallAsksTheStore()
    {
        var store = new FakeAccessStore();
        store.Roles["u1"] = "member";
        store.Members[(Room, "u1")] = true;
        var check = Check(store);

        for (var i = 0; i < 3; i++)
            Assert.True(await check.IsAllowedAsync(Room, "u1", "member", Ct));

        Assert.Equal(3, store.CombinedChecks);
    }

    [Fact]
    public async Task UncachedLookups_WithoutABatcher_AskTheStoreDirectly()
    {
        var store = new FakeAccessStore();
        store.Roles["u1"] = "member";
        store.Members[(Room, "u1")] = true;
        var check = Check(store);

        Assert.Equal(("member", true), await check.LookupAsync(Room, "u1", Ct));
        Assert.Equal(1, store.CombinedChecks);
        Assert.True(await check.IsMemberAsync(Room, "u1", Ct));
        Assert.False(await check.IsMemberAsync(Room, "u2", Ct));

        Assert.Equal(1, store.CombinedChecks);
        Assert.Equal(3, store.MembershipChecks);
    }

    [Fact]
    public async Task UncachedLookups_WithABatcher_GoThroughIt()
    {
        var store = new FakeAccessStore();
        store.Roles["u1"] = "member";
        store.Members[(Room, "u1")] = true;
        var (metrics, scope) = TestMetrics.Create();
        using var capture = new MetricCapture(scope);
        var check = new RoomAccessCheck(store, metrics, null, new AccessLookupBatcher(store,
            Options.Create(new DotwireOptions { AuthBatching = new AuthBatchingOptions { Enabled = true } }), metrics));

        Assert.Equal(("member", true), await check.LookupAsync(Room, "u1", Ct));
        Assert.True(await check.IsMemberAsync(Room, "u1", Ct));
        Assert.False(await check.IsMemberAsync(Room, "u2", Ct));

        Assert.Equal(3, capture.Count("dotwire.auth.batch.size"));
        Assert.Equal(3, store.CombinedChecks);
    }
}