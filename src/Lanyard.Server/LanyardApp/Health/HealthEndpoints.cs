using Lanyard.Application.Services.Health;
using Microsoft.Net.Http.Headers;

namespace Lanyard.App.Health;

// Two pages for machines that watch the site. They say "ok", or "not ok" with a 503, and no more:
// the reason goes in the log.
//
// Anonymous on purpose: an uptime monitor and Railway have no login. Short-circuited, so they're
// answered before the redirect to HTTPS (Railway asks over plain HTTP) and without the site's own
// headers. There's no rate limit, because a refused check would look like an outage and
// ISiteHealthService only asks the database twice a minute however often it's called.
public static class HealthEndpoints
{
    // For an outside monitor: also fails when the database does.
    public const string HealthPath = "/health";

    // For Railway's health check: fails only until the app has first been healthy.
    public const string StartedPath = "/health/started";

    // Some monitors only ask for the headers.
    private static readonly string[] Methods = [HttpMethods.Get, HttpMethods.Head];

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapMethods(HealthPath, Methods, async (HttpContext context, ISiteHealthService health) => Answer(context, await health.IsHealthyAsync()))
            .AllowAnonymous()
            .ShortCircuit();

        app.MapMethods(StartedPath, Methods, async (HttpContext context, ISiteHealthService health) => Answer(context, await health.HasStartedAsync()))
            .AllowAnonymous()
            .ShortCircuit();
    }

    public static bool IsHealthPage(PathString path) => path.StartsWithSegments(HealthPath);

    private static IResult Answer(HttpContext context, bool ok)
    {
        context.Response.Headers[HeaderNames.CacheControl] = "no-store";
        context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";

        return Results.Text(ok ? "ok" : "not ok", statusCode: ok ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
    }
}
