using Lanyard.Application.Services.Features;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Parties;

/// <summary>
/// Adds finished laser games to the party that played them, where a location has switched that on. It reads
/// saved games once a minute instead of being told of each one, so it can never hold up saving a game, and
/// after a restart it carries on from the last game it looked at. A game that more than one party could have
/// played, or that anybody has ever added or removed, is left for staff.
/// </summary>
public class PartyLaserGameAutoAddHostedService(
    ISystemDbContextFactory factory,
    IPartyDayEventBus events,
    TimeProvider timeProvider,
    ILogger<PartyLaserGameAutoAddHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    /// <summary>Longer than scores can still change for, so a correction in progress has been saved too.</summary>
    private static readonly TimeSpan WaitAfterGame = PartyLaserRules.ScoresFinalAfter + TimeSpan.FromSeconds(15);

    /// <summary>After longer than this switched off, older games are left for staff instead of read all at once.</summary>
    private static readonly TimeSpan GoesBack = TimeSpan.FromDays(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using PeriodicTimer timer = new(Interval);

            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await RunAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Failed to add laser games to parties automatically");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
    }

    /// <summary>Returns how many games were added to a party.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(cancellationToken);

        List<int> locationIds = await ctx.PartyLocationSettings
            .AsNoTracking()
            .TagWith("Locations that add laser games to parties automatically")
            .TagWithCallSite()
            .Where(x => x.AddLaserGamesAutomatically && x.Location!.IsActive)
            .Select(x => x.LocationId)
            .ToListAsync(cancellationToken);

        int added = 0;

        foreach (int locationId in locationIds)
        {
            try
            {
                if (await CompanyFeatureQueries.IsEnabledForLocationAsync(ctx, locationId, CompanyFeature.Parties, cancellationToken))
                {
                    added += await RunAsync(locationId, cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Nothing was saved, so the same games are looked at again in a minute.
                logger.LogError(ex, "Failed to add laser games to parties automatically at location {LocationId}", locationId);
            }
        }

        return added;
    }

    private async Task<int> RunAsync(int locationId, CancellationToken cancellationToken)
    {
        await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(cancellationToken);
        DateTime now = timeProvider.GetUtcNow().UtcDateTime;

        PartyLocationSettings settings = await ctx.PartyLocationSettings
            .TagWith("A location's laser tag settings, tracked to note the last game looked at")
            .TagWithCallSite()
            .Include(x => x.Location)
            .FirstAsync(x => x.LocationId == locationId, cancellationToken);

        // Switched on, but never given a starting point: start now rather than going back over old games.
        if (settings.LaserGamesAddedUntilUtc is not DateTime afterUtc)
        {
            settings.LaserGamesAddedUntilUtc = now;
            await ctx.SaveChangesAsync(cancellationToken);

            return 0;
        }

        if (afterUtc < now - GoesBack)
        {
            afterUtc = now - GoesBack;
        }

        List<Guid> kiosks = await PartyLaserGameStore.KiosksAsync(ctx, settings.Location!.CompanyId, locationId, cancellationToken);
        DateTime endedByUtc = now - WaitAfterGame;

        List<GameResult> finished = await ctx.GameResults
            .AsNoTracking()
            .TagWith("Laser games finished at a location since the last one looked at, to add to parties")
            .TagWithCallSite()
            .Where(x => kiosks.Contains(x.ClientId) && x.PlayedAtUtc > afterUtc && x.PlayedAtUtc <= endedByUtc)
            .OrderBy(x => x.PlayedAtUtc)
            .ToListAsync(cancellationToken);

        if (finished.Count == 0)
        {
            return 0;
        }

        settings.LaserGamesAddedUntilUtc = finished[^1].PlayedAtUtc;
        int added = await AddAsync(ctx, settings, kiosks, finished, now, cancellationToken);

        // The games and how far it got are saved together, so stopping here can't add one twice or miss one.
        await ctx.SaveChangesAsync(cancellationToken);

        if (added > 0)
        {
            logger.LogInformation("Added {Count} laser games to parties automatically at location {LocationId}", added, locationId);
            events.Publish(locationId);
        }

        return added;
    }

    private static async Task<int> AddAsync(ApplicationDbContext ctx, PartyLocationSettings settings, List<Guid> kiosks, List<GameResult> finished, DateTime now, CancellationToken cancellationToken)
    {
        DateTime firstUtc = finished.Min(PartyLaserGameStore.StartUtc), lastUtc = finished.Max(PartyLaserGameStore.StartUtc);
        DateTime endsAfterUtc = firstUtc - PartyLaserRules.AroundVisit - TimeSpan.FromMinutes(PartyDayRules.MaxDelayMinutes);
        DateTime startsByUtc = lastUtc + PartyLaserRules.AroundVisit;

        List<PartyBooking> parties = await ctx.PartyBookings
            .AsNoTracking()
            .TagWith("Parties at a location while some laser games were played, to find whose they were")
            .TagWithCallSite()
            .Where(x => x.LocationId == settings.LocationId && x.Status == PartyBookingStatus.Booked && x.StartUtc <= startsByUtc && x.EndUtc >= endsAfterUtc)
            .ToListAsync(cancellationToken);

        if (parties.Count == 0)
        {
            return 0;
        }

        List<Guid> partyIds = [.. parties.Select(x => x.Id)], finishedIds = [.. finished.Select(x => x.Id)];

        List<PartyLaserGame> links = await ctx.PartyLaserGames
            .AsNoTracking()
            .TagWith("What has been added to those parties, and every party each game was ever added to")
            .TagWithCallSite()
            .Where(x => partyIds.Contains(x.PartyBookingId) || finishedIds.Contains(x.GameResultId))
            .ToListAsync(cancellationToken);

        Dictionary<Guid, DateTime> marks = await PartyLaserGameStore.LaserMarksAsync(ctx, parties, cancellationToken);
        DateTime fromUtc = parties.Min(x => PartyLaserRules.Around(x).FromUtc), untilUtc = parties.Max(x => PartyLaserRules.Around(x).UntilUtc);
        List<GameResult> games = await PartyLaserGameStore.GamesAsync(ctx, kiosks, fromUtc, untilUtc, cancellationToken);
        int added = 0;

        foreach (GameResult game in games.Where(x => finishedIds.Contains(x.Id)))
        {
            // Somebody has already said whose game this is, or whose it isn't.
            if (links.Any(x => x.GameResultId == game.Id))
            {
                continue;
            }

            List<PartyBooking> players = [.. parties.Where(x => MayHavePlayed(x, game.Id))];

            if (players is not [PartyBooking party]
                || !PartyLaserRules.MayAddAutomatically(party, settings, Mark(party), GamesFor(party), links.Count(x => x.IsActive && x.PartyBookingId == party.Id), game.Id))
            {
                continue;
            }

            PartyLaserGame link = new()
            {
                Id = Guid.NewGuid(),
                CompanyId = party.CompanyId,
                PartyBookingId = party.Id,
                GameResultId = game.Id,
                IsAutomatic = true,
                AddedUtc = now
            };
            links.Add(link);
            ctx.PartyLaserGames.Add(link);
            added++;
        }

        return added;

        DateTime? Mark(PartyBooking party) => marks.TryGetValue(party.Id, out DateTime at) ? at : null;

        // Without the ones staff took away from it.
        List<LaserGameTime> GamesFor(PartyBooking party) => [.. games
            .Where(x => !links.Any(y => !y.IsActive && !y.IsUndone && y.PartyBookingId == party.Id && y.GameResultId == x.Id && !links.Any(z => z.IsActive && z.PartyBookingId == party.Id && z.GameResultId == x.Id)))
            .Select(x => new LaserGameTime(x.Id, PartyLaserGameStore.StartUtc(x)))];

        // As a suggestion, or as something it would add by itself. They differ when a game started just before the party did.
        bool MayHavePlayed(PartyBooking party, Guid gameId) =>
            PartyLaserRules.Match(party, settings, Mark(party), GamesFor(party)).Contains(gameId)
            || PartyLaserRules.MayAddAutomatically(party, settings, Mark(party), GamesFor(party), 0, gameId);
    }
}
