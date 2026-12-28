using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Parties;

public class PartyRoomAssigner(TimeProvider timeProvider, ILogger<PartyRoomAssigner> logger) : IPartyRoomAssigner
{
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ILogger<PartyRoomAssigner> _logger = logger;

    // Any number of our own: it keeps these locks apart from any others in the database.
    private const int RoomsLock = 7401;

    public async Task SaveAsync(ApplicationDbContext ctx, IReadOnlyCollection<PartyRoomDays> changed, CancellationToken cancellationToken = default)
    {
        List<(PartyRoomDays Changed, PartyRoomSetup Setup)> ruled = await LoadSetupsAsync(ctx, changed, cancellationToken);

        ForgetWholeVenue(ctx, ruled);
        KeepWholeVenue(ctx, ruled);

        if (ruled.Count == 0)
        {
            await ctx.SaveChangesAsync(cancellationToken);
            return;
        }

        IDbContextTransaction? transaction = await ShowDb.BeginTransactionIfSupportedAsync(ctx, cancellationToken);

        try
        {
            try
            {
                if (transaction is not null)
                {
                    // In order, so two saves that both need two locations can't wait on each other. Held until the commit.
                    foreach (int locationId in ruled.Select(x => x.Changed.LocationId).Distinct().Order())
                    {
                        await TakeTurnAsync(ctx, locationId, cancellationToken);
                    }
                }

                foreach ((PartyRoomDays days, PartyRoomSetup setup) in ruled)
                {
                    await SetRoomsAsync(ctx, days, setup, cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Couldn't set party rooms automatically at location {LocationId}", ruled[0].Changed.LocationId);

                // Postgres refuses everything else in a transaction that has had an error.
                if (transaction is not null)
                {
                    await transaction.DisposeAsync();
                    transaction = null;
                }
            }

            await ctx.SaveChangesAsync(cancellationToken);

            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }
        }
        finally
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync();
            }
        }
    }

    public async Task SaveAndPlaceAllAsync(ApplicationDbContext ctx, int locationId, CancellationToken cancellationToken = default)
    {
        await using IDbContextTransaction? transaction = await ShowDb.BeginTransactionIfSupportedAsync(ctx, cancellationToken);

        if (transaction is not null)
        {
            await TakeTurnAsync(ctx, locationId, cancellationToken);
        }

        await ctx.SaveChangesAsync(cancellationToken);

        if (await LoadSetupAsync(ctx, locationId, cancellationToken) is PartyRoomSetup setup)
        {
            DateTime todayUtc = RotaTime.StartOfDayUtc(RotaTime.Today(_timeProvider.GetUtcNow().UtcDateTime));

            List<DateTime> starts = await ctx.PartyBookings
                .AsNoTracking()
                .TagWith("When a location's coming parties start, to set all their rooms")
                .TagWithCallSite()
                .Where(x => x.LocationId == locationId && x.Status == PartyBookingStatus.Booked && x.StartUtc >= todayUtc)
                .Select(x => x.StartUtc)
                .ToListAsync(cancellationToken);

            if (starts.Count > 0)
            {
                await SetRoomsAsync(ctx, new PartyRoomDays(locationId, [.. starts.Select(RotaTime.LocalDate).Distinct()]), setup, cancellationToken);
                await ctx.SaveChangesAsync(cancellationToken);
            }
        }

        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }
    }

    private static Task TakeTurnAsync(ApplicationDbContext ctx, int locationId, CancellationToken cancellationToken) =>
        ctx.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({RoomsLock}, {locationId})", cancellationToken);

    private async Task<List<(PartyRoomDays Changed, PartyRoomSetup Setup)>> LoadSetupsAsync(ApplicationDbContext ctx, IReadOnlyCollection<PartyRoomDays> changed, CancellationToken cancellationToken)
    {
        List<(PartyRoomDays Changed, PartyRoomSetup Setup)> ruled = [];

        try
        {
            foreach (PartyRoomDays days in changed.Where(x => x.Days.Count > 0))
            {
                if (await LoadSetupAsync(ctx, days.LocationId, cancellationToken) is PartyRoomSetup setup)
                {
                    ruled.Add((days, setup));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Couldn't load the automatic party rooms rules");
        }

        return ruled;
    }

    // A party that becomes another type gives the whole venue back, even when no rule looks at it again:
    // automatic rooms are off, no rule matches it, or it has started.
    private static void ForgetWholeVenue(ApplicationDbContext ctx, List<(PartyRoomDays Changed, PartyRoomSetup Setup)> ruled)
    {
        foreach (EntityEntry<PartyBooking> entry in ctx.ChangeTracker.Entries<PartyBooking>().ToList())
        {
            PartyBooking party = entry.Entity;

            if (party.RoomSource != PartyRoomSource.WholeVenue || entry.State != EntityState.Modified || !HasNewType(entry))
            {
                continue;
            }

            PartyRoomSetup? setup = ruled.FirstOrDefault(x => x.Changed.LocationId == party.LocationId).Setup;

            if (setup is null || PartyRoomRules.RuleFor(party, setup.Rules)?.WholeVenue != true)
            {
                party.RoomSource = PartyRoomSource.Automatic;
            }
        }
    }

    // Picking a room for a party that has them all, or choosing no room for it, doesn't take it out of the whole venue while its
    // rule says it has it. Not even once it has started, when no rule looks at it again.
    private static void KeepWholeVenue(ApplicationDbContext ctx, List<(PartyRoomDays Changed, PartyRoomSetup Setup)> ruled)
    {
        foreach (EntityEntry<PartyBooking> entry in ctx.ChangeTracker.Entries<PartyBooking>().Where(x => x.State == EntityState.Modified).ToList())
        {
            PartyBooking party = entry.Entity;
            bool hadIt = PartyRooms.Normalise(entry.Property(x => x.Room).OriginalValue) is null
                && (entry.Property(x => x.RoomSource).OriginalValue == PartyRoomSource.WholeVenue
                    || entry.Property(x => x.HireKind).OriginalValue == PrivateHireKind.LaserTagAndPlay);

            if (hadIt && party.RoomSource == PartyRoomSource.Person
                && ruled.FirstOrDefault(x => x.Changed.LocationId == party.LocationId).Setup is PartyRoomSetup setup
                && PartyRoomRules.GivesWholeVenue(party.PartyType, party.HireKind, setup.Rules))
            {
                (party.Room, party.RoomSource) = (null, PartyRoomSource.WholeVenue);
            }
        }
    }

    private async Task SetRoomsAsync(ApplicationDbContext ctx, PartyRoomDays changed, PartyRoomSetup setup, CancellationToken cancellationToken)
    {
        List<PartyBooking> bookings = await LoadBookingsAsync(ctx, changed.LocationId, changed.Days, cancellationToken);
        HashSet<Guid> moved = [.. bookings.Where(x => HasMoved(ctx.Entry(x))).Select(x => x.Id)];
        HashSet<Guid> retyped = [.. bookings.Where(x => HasNewType(ctx.Entry(x))).Select(x => x.Id)];
        Dictionary<Guid, PartyPlace> plan = PartyRoomRules.Plan(setup, bookings, changed.Days.ToHashSet(), moved, retyped, _timeProvider.GetUtcNow().UtcDateTime);
        int count = 0;

        foreach (PartyBooking booking in bookings)
        {
            if (!plan.TryGetValue(booking.Id, out PartyPlace? place) || IsSame(booking, place))
            {
                continue;
            }

            // UpdateDate stays as it is: it says when someone last changed the booking, and a form
            // that's open on it would otherwise look out of date. A party that loses its room is still
            // marked automatic, so it gets the next one that's free.
            booking.Room = place.Room;
            booking.RoomSource = place.WholeVenue ? PartyRoomSource.WholeVenue : PartyRoomSource.Automatic;
            count++;
        }

        if (count > 0)
        {
            _logger.LogInformation("Set {Count} party room(s) automatically at location {LocationId}", count, changed.LocationId);
        }
    }

    private static bool IsSame(PartyBooking booking, PartyPlace place)
    {
        string? room = PartyRooms.Normalise(booking.Room);

        return place.WholeVenue == (booking.RoomSource == PartyRoomSource.WholeVenue)
            && (room is null || place.Room is null ? room == place.Room : PartyRooms.Matches(room, place.Room));
    }

    /// <summary>A location's automatic rooms, or null while they're switched off or have no rules.</summary>
    public static async Task<PartyRoomSetup?> LoadSetupAsync(ApplicationDbContext ctx, int locationId, CancellationToken cancellationToken)
    {
        PartyLocationSettings? settings = await ctx.PartyLocationSettings
            .AsNoTracking()
            .TagWith("A location's automatic party rooms setting, before its bookings are saved")
            .TagWithCallSite()
            .FirstOrDefaultAsync(x => x.LocationId == locationId && x.AutoRoomEnabled, cancellationToken);

        if (settings is null)
        {
            return null;
        }

        List<PartyRoom> rooms = await ctx.PartyRooms
            .AsNoTracking()
            .TagWith("Active party rooms at a location, to set rooms automatically")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.IsActive)
            .ToListAsync(cancellationToken);

        List<PartyRoomRule> rules = await ctx.PartyRoomRules
            .AsNoTracking()
            .TagWith("A location's party room rules, to set rooms automatically")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.IsActive)
            .ToListAsync(cancellationToken);

        return rules.Count == 0 ? null : PartyRoomRules.Setup(settings, rules, rooms);
    }

    // A day either side too, for a party that runs past midnight.
    private static async Task<List<PartyBooking>> LoadBookingsAsync(ApplicationDbContext ctx, int locationId, IReadOnlyCollection<DateOnly> days, CancellationToken cancellationToken)
    {
        DateTime fromUtc = RotaTime.StartOfDayUtc(days.Min().AddDays(-1));
        DateTime toUtc = RotaTime.StartOfDayUtc(days.Max().AddDays(2));

        List<Guid> loaded = [.. ctx.PartyBookings.Local.Select(x => x.Id)];

        List<PartyBooking> latest = await ctx.PartyBookings
            .AsNoTracking()
            .TagWith("Parties around the days whose rooms are being set, as they are now that no other save can set them")
            .TagWithCallSite()
            .Where(x => (x.LocationId == locationId && x.StartUtc >= fromUtc && x.StartUtc < toUtc) || loaded.Contains(x.Id))
            .ToListAsync(cancellationToken);

        Dictionary<Guid, PartyBooking> tracked = ctx.PartyBookings.Local.ToDictionary(x => x.Id);

        foreach (PartyBooking booking in latest)
        {
            if (tracked.TryGetValue(booking.Id, out PartyBooking? known))
            {
                CatchUp(ctx.Entry(known), ctx.Entry(booking));
            }
            else
            {
                ctx.Attach(booking);
            }
        }

        // Local holds what hasn't been saved yet as well: new parties, and ones moved to these days.
        return [.. ctx.PartyBookings.Local.Where(x => x.LocationId == locationId && x.StartUtc >= fromUtc && x.StartUtc < toUtc)];
    }

    // The caller loaded its parties before it was this save's turn, so someone may have changed them since.
    // What the caller is changing stays; the rest is brought up to date.
    private static void CatchUp(EntityEntry<PartyBooking> known, EntityEntry<PartyBooking> latest)
    {
        PropertyEntry room = known.Property(x => x.Room);
        PropertyEntry source = known.Property(x => x.RoomSource);

        // The two go together, and a party that's changing location doesn't take on a room from the old one.
        bool keepRoom = room.IsModified || source.IsModified || known.Property(x => x.LocationId).IsModified;

        foreach (PropertyEntry property in known.Properties.Where(x => !x.IsModified && !x.Metadata.IsPrimaryKey()))
        {
            if (keepRoom && (property.Metadata == room.Metadata || property.Metadata == source.Metadata))
            {
                continue;
            }

            property.OriginalValue = property.CurrentValue = latest.Property(property.Metadata).CurrentValue;
            property.IsModified = false;
        }

        if (keepRoom)
        {
            room.IsModified = source.IsModified = true;
        }
    }

    // New, put at another time or location, or reinstated.
    private static bool HasMoved(EntityEntry<PartyBooking> entry) =>
        entry.State == EntityState.Added
        || entry.Property(x => x.StartUtc).IsModified
        || entry.Property(x => x.EndUtc).IsModified
        || entry.Property(x => x.LocationId).IsModified
        || entry.Property(x => x.Status).IsModified;

    // Its own details now say it's another kind of party, so another rule may be the one for it.
    private static bool HasNewType(EntityEntry<PartyBooking> entry) =>
        entry.Property(x => x.PartyType).IsModified || entry.Property(x => x.HireKind).IsModified;
}
