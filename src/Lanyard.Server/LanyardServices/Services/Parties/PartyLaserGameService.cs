using Lanyard.Application.Services.Features;
using Lanyard.Application.Services.LaserGuns;
using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Enum;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Parties;

public class PartyLaserGameService(
    IDbContextFactory<ApplicationDbContext> factory,
    ICompanyFeatureService features,
    IPartyDayEventBus events,
    TimeProvider timeProvider,
    ILogger<PartyLaserGameService> logger) : IPartyLaserGameService
{
    /// <summary>How long after a party its games stay with it. The Privacy page says so too.</summary>
    public const int KeptForDays = 30;

    private const string NoAccess = "You can only see parties at your own location.";
    private const string NotFound = "Party not found.";
    private const string SwitchedOff = "Parties are switched off at this location.";
    private const string NotPlayedHere = "That game wasn't played here during the party.";

    private DateTime NowUtc => timeProvider.GetUtcNow().UtcDateTime;

    public Task<Result<PartyLaserGames>> GetAsync(LocationScope scope, Guid bookingId) =>
        WithPartyAsync(scope, bookingId, "load the party's laser games", async (ctx, party) =>
            Result<PartyLaserGames>.Ok(await LoadAsync(ctx, party)));

    public Task<Result<PartyLaserGames>> AddAsync(LocationScope scope, Guid bookingId, IReadOnlyCollection<Guid> gameIds, string actingUserId) =>
        WithPartyAsync(scope, bookingId, "add a laser game to the party", async (ctx, party) =>
        {
            PartyLaserGames before = await LoadAsync(ctx, party);

            if (gameIds.Except(before.Added.Concat(before.Suggested).Concat(before.Others).Select(x => x.GameId)).Any())
            {
                return Result<PartyLaserGames>.Fail(NotPlayedHere);
            }

            try
            {
                await AddMissingAsync(ctx, party, gameIds, actingUserId);
            }
            catch (DbUpdateException)
            {
                // Somebody else, or Lanyard, added one of them at the same moment. Add only what's still missing.
                ctx.ChangeTracker.Clear();
                await AddMissingAsync(ctx, party, gameIds, actingUserId);
            }

            events.Publish(party.LocationId);

            return Result<PartyLaserGames>.Ok(await LoadAsync(ctx, party));
        });

    private async Task AddMissingAsync(ApplicationDbContext ctx, PartyBooking party, IReadOnlyCollection<Guid> gameIds, string actingUserId)
    {
        List<Guid> already = await ctx.PartyLaserGames
            .AsNoTracking()
            .TagWith("Which laser games a party already has, before adding more")
            .TagWithCallSite()
            .Where(x => x.IsActive && x.PartyBookingId == party.Id)
            .Select(x => x.GameResultId)
            .ToListAsync();

        ctx.PartyLaserGames.AddRange(gameIds.Distinct().Except(already).Select(x => new PartyLaserGame
        {
            Id = Guid.NewGuid(),
            CompanyId = party.CompanyId,
            PartyBookingId = party.Id,
            GameResultId = x,
            AddedUtc = NowUtc,
            AddedByUserId = actingUserId
        }));

        await ctx.SaveChangesAsync();
    }

    public Task<Result<PartyLaserGames>> RemoveAsync(LocationScope scope, Guid bookingId, IReadOnlyCollection<Guid> gameIds, string actingUserId, bool undo = false) =>
        WithPartyAsync(scope, bookingId, "remove a laser game from the party", async (ctx, party) =>
        {
            List<PartyLaserGame> links = await ctx.PartyLaserGames
                .TagWith("The laser games being removed from a party")
                .TagWithCallSite()
                .Where(x => x.IsActive && x.PartyBookingId == party.Id && gameIds.Contains(x.GameResultId))
                .ToListAsync();

            foreach (PartyLaserGame link in links)
            {
                link.IsActive = false;
                link.RemovedUtc = NowUtc;
                link.RemovedByUserId = actingUserId;
                link.IsUndone = undo;
            }

            await ctx.SaveChangesAsync();
            events.Publish(party.LocationId);

            return Result<PartyLaserGames>.Ok(await LoadAsync(ctx, party));
        });

    public Task<Result<PartyCertificates>> GetCertificatesAsync(LocationScope scope, Guid bookingId, PartyCertificateChoice choice) =>
        WithPartyAsync(scope, bookingId, "make the certificate", async (ctx, party) =>
        {
            PartyLaserGames games = await LoadAsync(ctx, party);

            if (games.Added.Count == 0)
            {
                return Result<PartyCertificates>.Fail("Add the party's laser games first.");
            }

            if (!games.AreScoresFinal(NowUtc))
            {
                return Result<PartyCertificates>.Fail("The final scores aren't in yet. Try again in half a minute.");
            }

            List<PartyCertificate> items = choice.For switch
            {
                PartyCertificateFor.TopScore => [.. games.TopScores.Select(x => new PartyCertificate("Top score!", x.GunName, x.Score))],
                PartyCertificateFor.TopOfEachTeam => [.. games.TeamTopScores.Select(x => new PartyCertificate($"Top score for {x.Team}!", x.GunName, x.Score))],
                PartyCertificateFor.OneGun => [.. games.Guns
                    .Where(x => x.GameId == choice.GameId && x.GunNumber == choice.GunNumber)
                    .Select(x => new PartyCertificate(games.TopScores.Contains(x) ? "Top score!" : "Well played!", x.GunName, x.Score))],
                _ => []
            };

            return items.Count == 0
                ? Result<PartyCertificates>.Fail("There is no score to print.")
                : Result<PartyCertificates>.Ok(new PartyCertificates(party.CompanyId, party.LocationId, party.StartUtc, items));
        });

    // Loads the party and checks that it's theirs before anything else happens.
    private async Task<Result<T>> WithPartyAsync<T>(LocationScope scope, Guid bookingId, string action, Func<ApplicationDbContext, PartyBooking, Task<Result<T>>> act)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            PartyBooking? party = await ctx.PartyBookings
                .AsNoTracking()
                .TagWith("The party whose laser games are wanted, by id")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == bookingId);

            if (party is null)
            {
                return Result<T>.Fail(NotFound);
            }

            if (!scope.IsAdmin && scope.LocationId != party.LocationId)
            {
                return Result<T>.Fail(NoAccess);
            }

            return await features.IsEnabledForLocationAsync(party.LocationId, CompanyFeature.Parties)
                ? await act(ctx, party)
                : Result<T>.Fail(SwitchedOff);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to {Action} at party {PartyBookingId}", action, bookingId);

            return Result<T>.Fail($"Failed to {action}: {ex.Message}");
        }
    }

    // Says nothing about who may see it: callers check that first.
    private async Task<PartyLaserGames> LoadAsync(ApplicationDbContext ctx, PartyBooking party)
    {
        if (party.Status != PartyBookingStatus.Booked || party.EndUtc < NowUtc.AddDays(-KeptForDays))
        {
            return PartyLaserGames.None(party.Id, party.LocationId);
        }

        List<PartyLaserGame> links = await ctx.PartyLaserGames
            .AsNoTracking()
            .TagWith("The laser games added to a party, and those removed from it")
            .TagWithCallSite()
            .Where(x => x.PartyBookingId == party.Id)
            .ToListAsync();

        Dictionary<Guid, PartyLaserGame> active = links.Where(x => x.IsActive).ToDictionary(x => x.GameResultId);
        HashSet<Guid> removed = [.. links.Where(x => !x.IsActive && !x.IsUndone).Select(x => x.GameResultId).Where(x => !active.ContainsKey(x))];

        (DateTime fromUtc, DateTime untilUtc) = PartyLaserRules.Around(party);
        List<GameResult> around = await PartyLaserGameStore.GamesAsync(ctx,
            await PartyLaserGameStore.KiosksAsync(ctx, party.CompanyId, party.LocationId), fromUtc, untilUtc);

        // Added while the party was booked for another time that day, or before the kiosk moved.
        List<Guid> elsewhere = [.. active.Keys.Except(around.Select(x => x.Id))];
        List<GameResult> added = elsewhere.Count == 0 ? [] : await ctx.GameResults
            .AsNoTracking()
            .TagWith("Laser games added to a party that weren't played around its current time")
            .TagWithCallSite()
            .Include(x => x.PlayerScores)
            .Where(x => elsewhere.Contains(x.Id))
            .ToListAsync();

        added = [.. added
            .Concat(around.Where(x => active.ContainsKey(x.Id)))
            .Where(x => PartyLaserRules.Counts(party, PartyLaserGameStore.StartUtc(x)))
            .OrderBy(PartyLaserGameStore.StartUtc)];

        PartyLocationSettings? settings = await ctx.PartyLocationSettings
            .AsNoTracking()
            .TagWith("When a location's parties play laser tag, and which types of party do")
            .TagWithCallSite()
            .FirstOrDefaultAsync(x => x.LocationId == party.LocationId);

        Dictionary<Guid, DateTime> marks = await PartyLaserGameStore.LaserMarksAsync(ctx, [party]);

        // Once it has as many as the location's parties play, any more is for a person to say.
        bool hasAll = !PartyLaserRules.HasArena(party) && added.Count >= (settings ?? new PartyLocationSettings { LocationId = party.LocationId }).LaserGamesPerParty;
        HashSet<Guid> suggested = hasAll ? [] : [.. PartyLaserRules.Match(party, settings, marks.TryGetValue(party.Id, out DateTime marked) ? marked : null,
            around.Where(x => !removed.Contains(x.Id)).Select(x => new LaserGameTime(x.Id, PartyLaserGameStore.StartUtc(x))))];

        List<GameResult> all = [.. added.Union(around)];
        GunNameLookup names = await GunNameLookup.LoadAsync(ctx, all.Select(x => x.ClientId));
        ILookup<Guid, string> parties = await OtherPartiesAsync(ctx, party.Id, all);
        PartyLaserGameView View(GameResult game) => ToView(game, names, active.GetValueOrDefault(game.Id)?.IsAutomatic ?? false, [.. parties[game.Id]]);
        List<GameResult> rest = [.. around.Where(x => !active.ContainsKey(x.Id))];

        (List<PartyGunScore> guns, List<PartyGunScore> teams) = PartyLaserScores.Best(added, names);

        return new PartyLaserGames(party.Id, party.LocationId,
            [.. added.Select(View)],
            [.. rest.Where(x => suggested.Contains(x.Id)).Select(View)],
            [.. rest.Where(x => !suggested.Contains(x.Id)).Select(View)],
            [.. guns.Where(x => x.Score == guns[0].Score)],
            teams,
            guns,
            added.Count == 0 ? null : added.Max(x => x.PlayedAtUtc) + PartyLaserRules.ScoresFinalAfter);
    }

    // The other parties each game has been added to, for staff to see before they add it to this one as well.
    private static async Task<ILookup<Guid, string>> OtherPartiesAsync(ApplicationDbContext ctx, Guid partyId, List<GameResult> games)
    {
        List<Guid> ids = [.. games.Select(x => x.Id)];

        List<PartyLaserGame> links = ids.Count == 0 ? [] : await ctx.PartyLaserGames
            .AsNoTracking()
            .TagWith("Other parties that some laser games have been added to")
            .TagWithCallSite()
            .Include(x => x.PartyBooking)
            .Where(x => x.IsActive && x.PartyBookingId != partyId && ids.Contains(x.GameResultId) && x.PartyBooking!.Status == PartyBookingStatus.Booked)
            .ToListAsync();

        Dictionary<Guid, DateTime> starts = games.ToDictionary(x => x.Id, PartyLaserGameStore.StartUtc);

        return links
            .Where(x => PartyLaserRules.Counts(x.PartyBooking!, starts[x.GameResultId]))
            .OrderBy(x => x.PartyBooking!.StartUtc)
            .ToLookup(x => x.GameResultId, x => x.PartyBooking!.DisplayName);
    }

    private static PartyLaserGameView ToView(GameResult game, GunNameLookup names, bool isAutomatic, IReadOnlyList<string> alsoAt)
    {
        RecentGameDTO recent = GameResultService.ToRecentGame(game);
        string result = recent.WinningTeam is Team team ? $"{team} won"
            : recent.WinningGunId is int gun ? $"{GunLabel.For(gun, names.NameOf(game.ClientId, gun))} won"
            : "Draw";

        return new PartyLaserGameView(game.Id, recent.StartedAtUtc, recent.EndedAtUtc, result, recent.PlayerCount, isAutomatic, alsoAt);
    }
}
