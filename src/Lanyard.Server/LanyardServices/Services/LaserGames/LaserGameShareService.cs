using System.Security.Cryptography;
using Lanyard.Application.Services.Features;
using Lanyard.Application.Services.LaserArena;
using Lanyard.Application.Services.LaserGuns;
using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.LaserGames;

// Reads as the system, not as whoever is signed in: a member of staff who scans another company's
// code should see the game like anyone else. So every query here is held to one game or one kiosk.
public class LaserGameShareService(
    ISystemDbContextFactory factory,
    ICompanyLocationService companyLocationService,
    ILogger<LaserGameShareService> logger) : ILaserGameShareService
{
    // How long a link works after its game.
    private const int LinkMonths = 12;

    // 128 random bits, as 22 characters: short enough for a code that scans from across a room.
    private const int TokenBytes = 16;
    private const int TokenLength = 22;

    public static string NewToken() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(TokenBytes));

    public static string PathFor(string token) => $"/g/{token}";

    /// <summary>The location a kiosk is at, if phone results are switched on there. Null when they're off or its location can't be told.</summary>
    public static async Task<int?> FindSharingLocationAsync(ApplicationDbContext ctx, Guid clientId)
    {
        var kiosk = await ctx.Clients
            .AsNoTracking()
            .TagWith("Location of a laser game kiosk, to check whether phone results are on there")
            .TagWithCallSite()
            .Where(x => x.Id == clientId)
            .Select(x => new { x.CompanyId, x.LocationId })
            .FirstOrDefaultAsync();

        if (kiosk is null)
        {
            return null;
        }

        // The same rule as gun names: a kiosk with no location set is at the company's only one.
        int? locationId = kiosk.LocationId
            ?? ((await GunNameLookup.OnlyLocationsAsync(ctx, [kiosk.CompanyId])).TryGetValue(kiosk.CompanyId, out int only) ? only : null);

        return await IsOnAsync(ctx, locationId) ? locationId : null;
    }

    // A closed location drops off the page with its switch, so closing it has to stop its links too.
    private static async Task<bool> IsOnAsync(ApplicationDbContext ctx, int? locationId) =>
        locationId is int id
        && await ctx.Locations
            .AsNoTracking()
            .TagWith("Whether a laser game's location is still open, before showing its scores on a phone")
            .TagWithCallSite()
            .AnyAsync(x => x.Id == id && x.IsActive && x.Company!.IsActive)
        && await CompanyFeatureQueries.IsEnabledForLocationAsync(ctx, id, CompanyFeature.PhoneResults);

    public async Task<Result<SharedGameLink?>> GetLinkAsync(Guid gameResultId, int companyId)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            GameResult? game = await ctx.GameResults
                .AsNoTracking()
                .TagWith("The link to a finished laser game, for the code on the Arena screen")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == gameResultId && x.CompanyId == companyId && x.ShareToken != null);

            return Result<SharedGameLink?>.Ok(game is not null && await IsOnAsync(ctx, game.ShareLocationId)
                ? new SharedGameLink(game.ShareToken!, GameResultService.ToRecentGame(game).StartedAtUtc, game.StartedAtUtc is null, game.PlayedAtUtc)
                : null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load the link to game {GameResultId}", gameResultId);

            return Result<SharedGameLink?>.Fail($"Failed to load the game's link: {ex.Message}");
        }
    }

    public async Task<Result<SharedGame?>> GetGameAsync(string token)
    {
        if (token.Length != TokenLength)
        {
            return Result<SharedGame?>.Ok(null);
        }

        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            DateTime playedSinceUtc = DateTime.UtcNow.AddMonths(-LinkMonths);

            GameResult? game = await ctx.GameResults
                .AsNoTracking()
                .TagWith("A finished laser game and its scores, by the code in a player's link")
                .TagWithCallSite()
                .Include(x => x.PlayerScores)
                .FirstOrDefaultAsync(x => x.ShareToken == token && x.PlayedAtUtc >= playedSinceUtc);

            if (game is null || game.PlayerScores.Count == 0 || !await IsOnAsync(ctx, game.ShareLocationId))
            {
                return Result<SharedGame?>.Ok(null);
            }

            GunNameLookup names = await GunNameLookup.LoadAsync(ctx, [game.ClientId]);
            Result<CompanyBrandingInfo> branding = await companyLocationService.GetCompanyBrandingAsync(game.CompanyId);

            return Result<SharedGame?>.Ok(ToSharedGame(game, names, branding.Data?.Name ?? string.Empty));
        }
        catch (Exception ex)
        {
            // Without the token: whoever can read the log could open the game with it.
            logger.LogError(ex, "Failed to load a laser game for a player's phone");

            return Result<SharedGame?>.Fail($"Failed to load the game: {ex.Message}");
        }
    }

    // Ranked and named exactly as the Arena screen does it, so a phone never disagrees with the TV.
    private static SharedGame ToSharedGame(GameResult game, GunNameLookup names, string venue)
    {
        RecentGameDTO summary = GameResultService.ToRecentGame(game);
        List<ArenaPlayer> ranked = ArenaScreenDirector.Rank(game.PlayerScores.Select(x => new PlayerScoreDTO
        {
            GunId = x.GunId,
            GunName = names.NameOf(game.ClientId, x.GunId),
            Score = x.Score,
            Accuracy = x.Accuracy,
            Team = x.Team
        }));
        Dictionary<int, int> accuracy = game.PlayerScores.GroupBy(x => x.GunId).ToDictionary(x => x.Key, x => x.First().Accuracy);
        int red = ranked.Where(x => x.Team == "red").Sum(x => x.Score);
        int green = ranked.Where(x => x.Team == "green").Sum(x => x.Score);
        (string? winner, _) = ArenaScreenDirector.Winner(summary.IsSolo, ranked, red, green);

        return new SharedGame(
            venue,
            summary.StartedAtUtc,
            summary.StartIsEstimate,
            summary.IsSolo,
            winner switch
            {
                "red" => "Red won",
                "green" => "Green won",
                "solo" => $"{ranked[0].Label} won",
                _ => "Draw"
            },
            red,
            green,
            [.. ranked.Select(x => new SharedGamePlayer(
                x.Gun, x.Label, summary.IsSolo ? "solo" : x.Team ?? "solo", x.Rank, x.Score, accuracy[x.Gun]))]);
    }
}
