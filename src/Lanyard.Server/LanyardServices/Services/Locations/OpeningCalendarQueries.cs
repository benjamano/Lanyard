using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;

namespace Lanyard.Application.Services.Locations;

/// <summary>
/// Loads locations' opening calendars. Holidays count whether or not the location has shift
/// management on: this is the one place that decides that, for everything that reads opening hours.
/// </summary>
public static class OpeningCalendarQueries
{
    private static readonly OpeningCalendar _empty = new([], []);

    /// <summary>
    /// The calendars by location, good for every date from <paramref name="from"/> to
    /// <paramref name="to"/> (or onwards, when that's null). The caller has checked the ids belong to
    /// its company: some callers have no tenant filter. Read one with <see cref="For"/>.
    /// </summary>
    public static async Task<Dictionary<int, OpeningCalendar>> OpeningCalendarsAsync(
        this ApplicationDbContext ctx,
        IEnumerable<int> locationIds,
        DateOnly from,
        DateOnly? to = null,
        bool ignoreTenant = false,
        CancellationToken cancellationToken = default)
    {
        List<int> ids = [.. locationIds.Distinct()];

        if (ids.Count == 0)
        {
            return [];
        }

        // Hours past midnight belong to the day before.
        DateOnly first = from.AddDays(-1);

        IQueryable<LocationOpeningHours> hoursQuery = ctx.LocationOpeningHours
            .AsNoTracking()
            .TagWith("Active opening hours of some locations, for their opening calendars")
            .TagWithCallSite()
            .Where(x => ids.Contains(x.LocationId) && x.IsActive);

        IQueryable<RotaHoliday> holidayQuery = ctx.RotaHolidays
            .AsNoTracking()
            .TagWith("Holidays and closed days of some locations in a date range, for their opening calendars")
            .TagWithCallSite()
            .Where(x => ids.Contains(x.LocationId) && x.IsActive && x.EndDate >= first && (to == null || x.StartDate <= to));

        if (ignoreTenant)
        {
            hoursQuery = hoursQuery.IgnoreQueryFilters();
            holidayQuery = holidayQuery.IgnoreQueryFilters();
        }

        ILookup<int, LocationOpeningHours> hours = (await hoursQuery.ToListAsync(cancellationToken)).ToLookup(x => x.LocationId);
        ILookup<int, RotaHoliday> holidays = (await holidayQuery.ToListAsync(cancellationToken)).ToLookup(x => x.LocationId);

        return ids.ToDictionary(x => x, x => new OpeningCalendar(hours[x], holidays[x]));
    }

    public static OpeningCalendar For(this IReadOnlyDictionary<int, OpeningCalendar> calendars, int locationId) =>
        calendars.GetValueOrDefault(locationId, _empty);
}
