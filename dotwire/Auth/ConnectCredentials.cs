using System.Globalization;
using System.Security.Claims;
using Dotwire.Configuration;
using Microsoft.AspNetCore.Authentication.JwtBearer;

namespace Dotwire.Auth;

public enum ConnectCredentialOutcome
{
    None, TicketAccepted, TokenAllowed, TokenRefused,
    TicketInvalid, TicketExpired, TicketReplayed, TicketStoreFull, TicketOffRoute,
}

public static class ConnectCredentials
{
    public static ConnectCredentialOutcome Apply(MessageReceivedContext context, AuthOptions auth, ConnectTickets tickets)
    {
        var request = context.HttpContext.Request;
        string? candidate = null;
        var fromQuery = false;
        string? header = request.Headers.Authorization;
        if (!string.IsNullOrEmpty(header))
        {
            if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                var credential = header.AsSpan("Bearer ".Length).Trim();
                if (credential.StartsWith(ConnectTickets.Prefix, StringComparison.Ordinal)
                    || TokenRules.IsConnectRoute(request.Method, request.Path))
                    candidate = credential.ToString();
            }
        }
        else if (TokenRules.AcceptsQueryToken(request.Method, request.Path))
        {
            candidate = request.Query["access_token"];
            fromQuery = true;
        }

        if (string.IsNullOrEmpty(candidate))
            return ConnectCredentialOutcome.None;

        var connectRoute = TokenRules.IsConnectRoute(request.Method, request.Path);

        if (ConnectTickets.IsTicket(candidate))
        {
            if (!connectRoute)
            {
                context.Fail("Connect tickets are accepted only on hub and SSE connects.");
                return ConnectCredentialOutcome.TicketOffRoute;
            }

            var claims = tickets.Redeem(candidate, out var failure);
            if (claims is null)
            {
                context.Fail("Connect ticket was not accepted.");
                return failure switch
                {
                    ConnectTicketFailure.Expired => ConnectCredentialOutcome.TicketExpired,
                    ConnectTicketFailure.Replayed => ConnectCredentialOutcome.TicketReplayed,
                    ConnectTicketFailure.StoreFull => ConnectCredentialOutcome.TicketStoreFull,
                    _ => ConnectCredentialOutcome.TicketInvalid,
                };
            }

            var identity = new ClaimsIdentity(JwtBearerDefaults.AuthenticationScheme, "sub", ClaimsIdentity.DefaultRoleClaimType);
            identity.AddClaim(new Claim("sub", claims.Sub));
            identity.AddClaim(new Claim("dw:role", claims.Role));
            if (claims.Actor is not null)
                identity.AddClaim(new Claim("dw:actor", claims.Actor));
            identity.AddClaim(new Claim("iat", claims.Iat.ToString(CultureInfo.InvariantCulture)));
            identity.AddClaim(new Claim("exp", claims.Exp.ToString(CultureInfo.InvariantCulture)));
            context.Principal = new ClaimsPrincipal(identity);
            context.Properties.IssuedUtc = DateTimeOffset.FromUnixTimeSeconds(claims.Iat);
            context.Properties.ExpiresUtc = DateTimeOffset.FromUnixTimeSeconds(claims.Exp);
            context.Success();
            return ConnectCredentialOutcome.TicketAccepted;
        }

        if (connectRoute)
        {
            if (!auth.AllowTokenConnects)
            {
                context.Fail("Hub and SSE connects need a connect ticket from POST /realtime/ticket.");
                return ConnectCredentialOutcome.TokenRefused;
            }

            if (fromQuery)
                context.Token = candidate;
            return ConnectCredentialOutcome.TokenAllowed;
        }

        if (fromQuery)
            context.Token = candidate;
        return ConnectCredentialOutcome.None;
    }

    public static string TransportOf(PathString path) =>
        path.StartsWithSegments("/hub/rooms") ? "hub" : "sse";
}
