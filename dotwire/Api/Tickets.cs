using System.Globalization;
using System.Security.Claims;
using Dotwire.Auth;

namespace Dotwire.Api;

public sealed record ConnectTicketResponse(string Ticket);

public static class Tickets
{
    public static void MapTicketEndpoint(WebApplication app)
    {
        app.MapPost("/realtime/ticket", (HttpContext http, ConnectTickets tickets) =>
            {
                var user = http.User;
                http.Response.Headers.CacheControl = "no-store";
                return TypedResults.Ok(new ConnectTicketResponse(tickets.Issue(
                    user.FindFirstValue("sub")!,
                    user.FindFirstValue("dw:role")!,
                    user.FindFirstValue("dw:actor"),
                    long.Parse(user.FindFirstValue("iat")!, CultureInfo.InvariantCulture),
                    long.Parse(user.FindFirstValue("exp")!, CultureInfo.InvariantCulture))));
            })
            .RequireAuthorization()
            .RequireRateLimiting("read");
    }
}
