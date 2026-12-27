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
        List<(PartyRoomDays Changed, PartyRoomRule Rule)> ruled = await LoadRulesAsync(ctx, changed, cancellationToken);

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

                foreach ((PartyRoomDays days, PartyRoomRule rule) in ruled)
                {
                    await SetRoomsAsync(ctx, days, rule, cancellationToken);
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

    public async Task SaveAndPlaceAllAsync(ApplicationDbContext ctx, int locationId, bool startAgain, CancellationToken cancellationToken = default)
    {
        await using IDbContextTransaction? transaction = await ShowDb.BeginTransactionIfSupportedAsync(ctx, cancellationToken);

        if (transaction is not null)
        {
            await TakeTurnAsync(ctx, locationId, cancellationToken);
        }

        await ctx.SaveChangesAsync(cancellationToken);

        if (await LoadRuleAsync(ctx, locationId, cancellationToken) is PartyRoomRule rule)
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
                await SetRoomsAsync(ctx, new PartyRoomDays(locationId, [.. starts.Select(RotaTime.LocalDate).Distinct()]), rule, cancellationToken, startAgain);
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

    private async Task<List<(PartyRoomDays Changed, PartyRoomRule Rule)>> LoadRulesAsync(ApplicationDbContext ctx, IReadOnlyCollection<PartyRoomDays> changed, CancellationToken cancellationToken)
    {
        List<(PartyRoomDays Changed, PartyRoomRule Rule)> ruled = [];

        try
        {
            foreach (PartyRoomDays days in changed.Where(x => x.Days.Count > 0))
            {
                if (await LoadRuleAsync(ctx, days.LocationId, cancellationToken) is PartyRoomRule rule)
                {
                    ruled.Add((days, rule));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Couldn't load the automatic party rooms setting");
        }

        return ruled;
    }

    private async Task SetRoomsAsync(ApplicationDbContext ctx, PartyRoomDays changed, PartyRoomRule rule, CancellationToken cancellationToken, bool startAgain = false)
    {
        List<PartyBooking> bookings = await LoadBookingsAsync(ctx, changed.LocationId, changed.Days, cancellationToken);
        HashSet<Guid> moved = [.. bookings.Where(x => HasMoved(ctx.Entry(x))).Select(x => x.Id)];
        Dictionary<Guid, string?> plan = PartyRoomRules.Plan(rule, bookings, changed.Days.ToHashSet(), moved, _timeProvider.GetUtcNow().UtcDateTime, startAgain);
        int count = 0;

        foreach (PartyBooking booking in bookings)
        {
            if (!plan.TryGetValue(booking.Id, out string? room) || IsSame(PartyRooms.Normalise(booking.Room), room))
            {
                continue;
            }

            // UpdateDate stays as it is: it says when someone last changed the booking, and a form
            // that's open on it would otherwise look out of date. A party that loses its room is still
            // marked automatic, so it gets the next one that's free.
            booking.Room = room;
            booking.RoomSource = PartyRoomSource.Automatic;
            count++;
        }

        if (count > 0)
        {
            _logger.LogInformation("Set {Count} party room(s) automatically at location {LocationId}", count, changed.LocationId);
        }
    }

    private static bool IsSame(string? now, string? planned) =>
        now is null || planned is null ? now == planned : PartyRooms.Matches(now, planned);

    // Null while it's switched off, has nothing to go by, or its room has been removed.
    private static async Task<PartyRoomRule?> LoadRuleAsync(ApplicationDbContext ctx, int locationId, CancellationToken cancellationToken)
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
            .TagWith("Active party rooms at a location in order, to set rooms automatically")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.IsActive)
            .OrderBy(x => x.SortOrder)
            .ThenBy(x => x.Name)
            .ToListAsync(cancellationToken);

        return rooms.FirstOrDefault(x => x.Id == settings.AutoRoomId) is PartyRoom laserRoom
            ? new PartyRoomRule(PartyRoomRules.ParseWords(settings.AutoRoomWords), laserRoom.Name, [.. rooms.Select(x => x.Name)], settings.AutoRoomSinceUtc)
            : null;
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
}
