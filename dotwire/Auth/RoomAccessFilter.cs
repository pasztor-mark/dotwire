using System.Security.Claims;

namespace Dotwire.Auth;

public sealed class RoomAccessFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(
        EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var sub = http.User.FindFirstValue("sub")!;
        var claimedRole = http.User.FindFirstValue("dw:role")!;

        if (!Guid.TryParse(http.Request.RouteValues["roomId"] as string, out var roomId))
        {
            var store = http.RequestServices.GetRequiredService<IAccessStore>();
            return await store.GetRoleAsync(sub, http.RequestAborted) == claimedRole
                ? TypedResults.NotFound()
                : TypedResults.StatusCode(StatusCodes.Status403Forbidden);
        }

        var access = http.RequestServices.GetRequiredService<RoomAccessCheck>();
        return await access.IsAllowedAsync(roomId, sub, claimedRole, http.RequestAborted)
            ? await next(context)
            : TypedResults.StatusCode(StatusCodes.Status403Forbidden);
    }
}