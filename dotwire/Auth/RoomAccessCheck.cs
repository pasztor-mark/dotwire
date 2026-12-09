using System.Diagnostics;
using Dotwire.Configuration;

namespace Dotwire.Auth;

public sealed class RoomAccessCheck(
    IAccessStore store,
    DotwireMetrics metrics,
    AccessCache? cache,
    AccessLookupBatcher? batcher)
{
    public async ValueTask<bool> IsAllowedAsync(Guid roomId, string sub, string claimedRole, CancellationToken ct)
    {
        if (cache?.TryGet(roomId, sub, out var cachedRole) == true)
        {
            metrics.AuthCacheLookup(hit: true);
            return cachedRole == claimedRole;
        }
        if (cache is not null)
            metrics.AuthCacheLookup(hit: false);

        var token = cache?.BeginRead();
        var started = Stopwatch.GetTimestamp();
        var (role, isMember) = batcher is not null
            ? await batcher.LookupAsync(roomId, sub, ct)
            : await store.GetRoleAndMembershipAsync(roomId, sub, ct);
        metrics.AuthLookup(batcher is not null ? "batched" : "direct", Stopwatch.GetElapsedTime(started));

        if (role is not null && isMember)
            cache?.Store(roomId, sub, role, token!.Value);

        return role is not null && isMember && role == claimedRole;
    }

    public Task<(string? Role, bool IsMember)> LookupAsync(Guid roomId, string sub, CancellationToken ct) =>
        batcher is not null
            ? batcher.LookupAsync(roomId, sub, ct)
            : store.GetRoleAndMembershipAsync(roomId, sub, ct);

    public async Task<bool> IsMemberAsync(Guid roomId, string sub, CancellationToken ct) =>
        batcher is not null
            ? (await batcher.LookupAsync(roomId, sub, ct)).IsMember
            : await store.IsMemberAsync(roomId, sub, ct);
}