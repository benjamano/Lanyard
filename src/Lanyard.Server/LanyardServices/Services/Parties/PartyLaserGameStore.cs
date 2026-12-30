using Lanyard.Application.Services.Insights;
using Lanyard.Application.Services.LaserGuns;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;

namespace Lanyard.Application.Services.Parties;

/// <summary>
/// The reads that suggesting a party's laser games and adding them automatically share, so both go by the
/// same games. Safe on an unfiltered (system) context: everything is limited to one company and location.
/// </summary>
internal static class PartyLaserGameStore
{
    public static DateTime StartUtc(GameResult game) => GameResultService.ToRecentGame(game).StartedAtUtc;

    /// <summary>The kiosks whose games were played at a location.</summary>
    public static async Task<List<Guid>> KiosksAsync(ApplicationDbContext ctx, int companyId, int locationId, CancellationToken cancellationToken = default)
    {
        bool isOnlyLocation = (await GunNameLookup.OnlyLocationsAsync(ctx, [companyId], cancellationToken)).GetValueOrDefault(companyId) == locationId;

        return await ctx.Clients
            .AsNoTracking()
            .TagWith("The kiosks at a party's location, to find the laser games played there")
            .TagWithCallSite()
            .Where(x => x.CompanyId == companyId && (x.LocationId == locationId || (isOnlyLocation && x.LocationId == null)))
            .Select(x => x.Id)
            .ToListAsync(cancellationToken);
    }

    /// <summary>Games that started in a period, oldest first. One nobody scored in was a false start, so it's left out.</summary>
    public static async Task<List<GameResult>> GamesAsync(ApplicationDbContext ctx, List<Guid> kioskIds, DateTime fromUtc, DateTime untilUtc, CancellationToken cancellationToken = default)
    {
        if (kioskIds.Count == 0)
        {
            return [];
        }

        DateTime endedByUtc = untilUtc + InsightsRules.MaxGameLength;

        List<GameResult> games = await ctx.GameResults
            .AsNoTracking()
            .TagWith("Laser games played at a location around the time of a party, with their scores")
            .TagWithCallSite()
            .Include(x => x.PlayerScores)
            .Where(x => kioskIds.Contains(x.ClientId) && x.PlayedAtUtc >= fromUtc && x.PlayedAtUtc < endedByUtc && x.PlayerScores.Any(y => y.Score > 0))
            .ToListAsync(cancellationToken);

        return [.. games.Where(x => StartUtc(x) >= fromUtc && StartUtc(x) < untilUtc).OrderBy(StartUtc)];
    }

    /// <summary>When staff marked laser tag as started at each of these parties, on the day it's booked for now.</summary>
    public static async Task<Dictionary<Guid, DateTime>> LaserMarksAsync(ApplicationDbContext ctx, IReadOnlyCollection<PartyBooking> parties, CancellationToken cancellationToken = default)
    {
        List<Guid> ids = [.. parties.Select(x => x.Id)];

        List<PartyDayStep> marks = await ctx.PartyDaySteps
            .AsNoTracking()
            .TagWith("When laser tag was marked as started at some parties")
            .TagWithCallSite()
            .Where(x => x.IsActive && x.Step == PartyDayStepKind.LaserTag && ids.Contains(x.PartyBookingId))
            .ToListAsync(cancellationToken);

        return parties
            .Select(party => (party.Id, Mark: marks.FirstOrDefault(x => x.PartyBookingId == party.Id && x.Day == RotaTime.LocalDate(party.StartUtc))))
            .Where(x => x.Mark is not null)
            .ToDictionary(x => x.Id, x => x.Mark!.DoneUtc);
    }
}
