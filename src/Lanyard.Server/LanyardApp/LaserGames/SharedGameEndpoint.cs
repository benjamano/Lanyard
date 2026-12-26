using Lanyard.Application.Services.LaserGames;
using Lanyard.Infrastructure.DTO;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Net.Http.Headers;

namespace Lanyard.App.LaserGames;

// The page a player opens by scanning the code on the Arena screen.
//
// An endpoint of its own rather than a routed Blazor page: it's plain HTML with no scripts, cookies
// or live connection, so it opens quickly on a phone on the venue's wifi and a whole game of players
// costs the server a few reads.
//
// Anonymous on purpose: the random code in the address is what lets someone in, and all it opens is
// one game's scores by gun. An unknown, expired or switched-off link all get the same answer.
public static class SharedGameEndpoint
{
    public const string RateLimitPolicy = "shared-laser-game";

    public static void Map(IEndpointRouteBuilder app) =>
        app.MapGet(LaserGameShareService.PathFor("{token}"), GetAsync)
            .AllowAnonymous()
            .RequireRateLimiting(RateLimitPolicy);

    // The gun is text so that a mangled address still opens the game.
    private static async Task<RazorComponentResult<SharedGamePage>> GetAsync(string token, string? gun, HttpContext context, ILaserGameShareService shareService)
    {
        Result<SharedGame?> result = await shareService.GetGameAsync(token);
        SharedGame? game = result.Data;

        // Short, because the last scores can still be corrected in the half minute after a game.
        context.Response.Headers[HeaderNames.CacheControl] = game is null ? "no-store" : "private, max-age=30";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";

        return new RazorComponentResult<SharedGamePage>(new Dictionary<string, object?>
        {
            [nameof(SharedGamePage.Game)] = game,
            [nameof(SharedGamePage.Token)] = token,
            [nameof(SharedGamePage.Gun)] = int.TryParse(gun, out int number) ? number : null,
            [nameof(SharedGamePage.Failed)] = !result.IsSuccess
        })
        {
            StatusCode = !result.IsSuccess ? StatusCodes.Status503ServiceUnavailable
                : game is null ? StatusCodes.Status404NotFound
                : StatusCodes.Status200OK
        };
    }
}
