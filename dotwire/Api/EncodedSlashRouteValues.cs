using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing.Patterns;

namespace Dotwire.Api;

public static class EncodedSlashRouteValues
{
    public static Task Restore(HttpContext context, RequestDelegate next)
    {
        var raw = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (raw is null || raw.IndexOf("%2F", StringComparison.OrdinalIgnoreCase) < 0 || context.GetEndpoint() is not RouteEndpoint endpoint)
            return next(context);

        var query = raw.IndexOf('?');
        var rawSegments = (query < 0 ? raw : raw[..query]).TrimEnd('/').Split('/');
        var pattern = endpoint.RoutePattern.PathSegments;
        var offset = rawSegments.Length - pattern.Count;
        if (offset < 0)
            return BadRequest(context);

        for (var i = 0; i < pattern.Count; i++)
        {
            var segment = Uri.UnescapeDataString(rawSegments[offset + i]);
            switch (pattern[i].Parts)
            {
                case [RoutePatternLiteralPart literal] when string.Equals(literal.Content, segment, StringComparison.OrdinalIgnoreCase):
                    break;
                case [RoutePatternParameterPart { IsCatchAll: false } parameter]:
                    context.Request.RouteValues[parameter.Name] = segment;
                    break;
                default:
                    return BadRequest(context);
            }
        }

        return next(context);
    }

    private static Task BadRequest(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return Task.CompletedTask;
    }
}
