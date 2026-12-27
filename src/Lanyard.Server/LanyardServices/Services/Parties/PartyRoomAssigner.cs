using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Parties;

public class PartyRoomAssigner(TimeProvider timeProvider, ILogger<PartyRoomAssigner> logger) : IPartyRoomAssigner
{
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ILogger<PartyRoomAssigner> _logger = logger;

    public async Task ApplyAsync(ApplicationDbContext ctx, int locationId, IReadOnlyCollection<DateOnly> days, CancellationToken cancellationToken = default)
    {
        if (days.Count == 0)
        {
            return;
        }

        try
        {
            if (await LoadRuleAsync(ctx, locationId, cancellationToken) is not PartyRoomRule rule)
            {
                return;
            }

            List<PartyBooking> bookings = await LoadBookingsAsync(ctx, locationId, days, cancellationToken);
            HashSet<Guid> moved = [.. bookings.Where(x => HasMoved(ctx.Entry(x))).Select(x => x.Id)];
            Dictionary<Guid, string?> plan = PartyRoomRules.Plan(rule, bookings, days.ToHashSet(), moved, _timeProvider.GetUtcNow().UtcDateTime);
            int changed = 0;

            foreach (PartyBooking booking in bookings)
            {
                if (!plan.TryGetValue(booking.Id, out string? room) || (PartyRooms.Normalise(booking.Room) is string now ? room is not null && PartyRooms.Matches(now, room) : room is null))
                {
                    continue;
                }

                // UpdateDate stays as it is: it says when someone last changed the booking, and a form
                // that's open on it would otherwise look out of date.
                booking.Room = room;
                booking.RoomSource = room is null ? PartyRoomSource.NotChosen : PartyRoomSource.Automatic;
                changed++;
            }

            if (changed > 0)
            {
                _logger.LogInformation("Set {Count} party room(s) automatically at location {LocationId}", changed, locationId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Couldn't set party rooms automatically at location {LocationId}", locationId);
        }
    }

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

        await ctx.PartyBookings
            .TagWith("Parties around the days whose rooms are being set, tracked so their room can change")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.StartUtc >= fromUtc && x.StartUtc < toUtc)
            .LoadAsync(cancellationToken);

        // Local holds what hasn't been saved yet as well: new parties, and ones moved to these days.
        return [.. ctx.PartyBookings.Local.Where(x => x.LocationId == locationId && x.StartUtc >= fromUtc && x.StartUtc < toUtc)];
    }

    // New, put at another time or location, or reinstated.
    private static bool HasMoved(EntityEntry<PartyBooking> entry) =>
        entry.State == EntityState.Added
        || entry.Property(x => x.StartUtc).IsModified
        || entry.Property(x => x.EndUtc).IsModified
        || entry.Property(x => x.LocationId).IsModified
        || entry.Property(x => x.Status).IsModified;
}
