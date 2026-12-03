using Dotwire.Auth;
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
}