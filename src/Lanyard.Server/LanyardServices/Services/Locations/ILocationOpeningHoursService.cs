using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Application.Services.Locations;

/// <summary>
/// One opening window, venue-local. A ClosesAt at or before OpensAt runs past midnight.
/// </summary>
public sealed record OpeningHoursWindow(DayOfWeek DayOfWeek, TimeOnly OpensAt, TimeOnly ClosesAt);

public interface ILocationOpeningHoursService
{
    /// <summary>
    /// One of the location's weeks, Monday first, then by opening time. An empty holiday week means
    /// school and bank holidays use the usual one.
    /// </summary>
    Task<Result<List<OpeningHoursWindow>>> GetOpeningHoursAsync(int locationId, OpeningHoursWeek week = OpeningHoursWeek.Usual);

    /// <summary>
    /// Replaces the weeks passed; one left null stays as it is. A day with no windows is closed.
    /// Windows that are unchanged keep their rows; removed ones are soft-deleted.
    /// </summary>
    Task<Result<bool>> SaveOpeningHoursAsync(int locationId, IReadOnlyList<OpeningHoursWindow>? usualWeek, IReadOnlyList<OpeningHoursWindow>? holidayWeek = null);

    /// <summary>When the location is open on each date in the range, holidays included.</summary>
    Task<Result<OpeningCalendar>> GetCalendarAsync(int locationId, DateOnly from, DateOnly to);
}
