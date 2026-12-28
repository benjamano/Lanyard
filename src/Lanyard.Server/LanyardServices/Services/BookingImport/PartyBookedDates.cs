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
    private const int DaysBetweenTries = 7;

    // The party days to read, each as a report of its own. The parties in the report just imported (refs) come
    // first. Finished ones from before it are looked up once, a month each run, so a long history isn't asked for at once.
    public static async Task<IReadOnlyList<(DateOnly From, DateOnly To)>> DaysToReadAsync(ApplicationDbContext ctx, int locationId, IReadOnlyCollection<string> refs,
        DateOnly today, int windowBackDays, DateTime now, CancellationToken ct)
    {
        DateTime tryAgain = now.AddDays(-DaysBetweenTries);
        DateTime windowStart = RotaTime.StartOfDayUtc(today.AddDays(-windowBackDays));
        DateTime earliest = RotaTime.StartOfDayUtc(today.AddDays(-MostDaysBack));

        List<DateTime> current = await ctx.PartyBookings
            .AsNoTracking()
            .TagWith("Days of the parties just imported that have no booked date, to read it for")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.ExternalSource == BookingImportService.Source && x.ExternalBookedAtUtc == null
                && (x.ExternalBookedAtCheckedUtc == null || x.ExternalBookedAtCheckedUtc < tryAgain) && refs.Contains(x.ExternalRef!))
            .Select(x => x.StartUtc)
            .ToListAsync(ct);

        DateTime? past = await ctx.PartyBookings
            .AsNoTracking()
            .TagWith("Latest finished party whose booked date was never looked up, to read its month")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.ExternalSource == BookingImportService.Source && x.ExternalBookedAtUtc == null
                && x.ExternalBookedAtCheckedUtc == null && x.StartUtc >= earliest && x.StartUtc < windowStart)
            .MaxAsync(x => (DateTime?)x.StartUtc, ct);

        List<(DateOnly, DateOnly)> days = [];

        if (current.Count > 0)
        {
            days.Add((RotaTime.LocalDate(current.Min()), RotaTime.LocalDate(current.Max())));
        }

        if (past is DateTime latest)
        {
            DateOnly last = RotaTime.LocalDate(latest);
            days.Add((last.AddMonths(-1), last));
        }

        return days;
    }

    // Nobody sees this as a change to the party, so it isn't marked or counted as one.
    public static async Task SaveAsync(ApplicationDbContext ctx, int locationId, DateOnly from, DateOnly to, IReadOnlyDictionary<string, DateTime> booked, DateTime now, CancellationToken ct)
    {
        DateTime fromUtc = RotaTime.StartOfDayUtc(from);
        DateTime toUtc = RotaTime.StartOfDayUtc(to.AddDays(1));

        List<PartyBooking> parties = await ctx.PartyBookings
            .TagWith("Imported parties without their booked date in the days just read, to fill it in")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.ExternalSource == BookingImportService.Source && x.ExternalBookedAtUtc == null
                && x.StartUtc >= fromUtc && x.StartUtc < toUtc)
            .ToListAsync(ct);

        foreach (PartyBooking party in parties)
        {
            party.ExternalBookedAtCheckedUtc = now;

            if (party.ExternalRef is string reference && booked.TryGetValue(reference, out DateTime at))
            {
                party.ExternalBookedAtUtc = RotaTime.ToUtc(DateOnly.FromDateTime(at), TimeOnly.FromDateTime(at));
            }
        }

        await ctx.SaveChangesAsync(ct);
    }
}
