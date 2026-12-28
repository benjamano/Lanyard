using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;

namespace Lanyard.Application.Services.BookingImport;

// Fills in when imported parties were booked. It takes a report of its own and never changes, so it's only
// read while a party is without it.
internal static class PartyBookedDates
{
    private const int MostDaysBack = 400;

    // The party days to read, or null when there's nothing to fill in. refs are the parties in the report just
    // imported. The first time at a location, the finished parties it already has are looked up too.
    public static async Task<(DateOnly From, DateOnly To)?> DaysToReadAsync(ApplicationDbContext ctx, int locationId, IReadOnlyCollection<string> refs, DateOnly today, CancellationToken ct)
    {
        bool first = !await ctx.PartyBookings
            .AsNoTracking()
            .TagWith("Whether any imported party at a location has its booked date yet")
            .TagWithCallSite()
            .AnyAsync(x => x.LocationId == locationId && x.ExternalSource == BookingImportService.Source && x.ExternalBookedAtUtc != null, ct);
        DateTime since = RotaTime.StartOfDayUtc(today.AddDays(-MostDaysBack));

        List<DateTime> starts = await ctx.PartyBookings
            .AsNoTracking()
            .TagWith("Days of imported parties without their booked date, to read it for")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.ExternalSource == BookingImportService.Source && x.ExternalBookedAtUtc == null
                && x.StartUtc >= since && (first || refs.Contains(x.ExternalRef!)))
            .Select(x => x.StartUtc)
            .ToListAsync(ct);

        return starts.Count == 0 ? null : (RotaTime.LocalDate(starts.Min()), RotaTime.LocalDate(starts.Max()));
    }

    // Nobody sees this as a change to the party, so it isn't marked or counted as one.
    public static async Task SaveAsync(ApplicationDbContext ctx, int locationId, IReadOnlyDictionary<string, DateTime> booked, CancellationToken ct)
    {
        List<string> refs = [.. booked.Keys];
        List<PartyBooking> parties = await ctx.PartyBookings
            .TagWith("Imported parties without their booked date, to fill it in")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.ExternalSource == BookingImportService.Source && x.ExternalBookedAtUtc == null && refs.Contains(x.ExternalRef!))
            .ToListAsync(ct);

        foreach (PartyBooking party in parties)
        {
            DateTime at = booked[party.ExternalRef!];
            party.ExternalBookedAtUtc = RotaTime.ToUtc(DateOnly.FromDateTime(at), TimeOnly.FromDateTime(at));
        }

        await ctx.SaveChangesAsync(ct);
    }
}
