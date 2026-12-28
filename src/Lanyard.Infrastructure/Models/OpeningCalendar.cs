using Lanyard.Infrastructure.Enum;

namespace Lanyard.Infrastructure.Models;

/// <summary>
/// When one location is open, date by date: its weekly hours together with its holidays. Everything
/// that asks "is it open?" goes through this, so they all agree.
/// </summary>
/// <remarks>
/// A day marked Closed has no hours. A school or bank holiday has the holiday week's hours, or the
/// usual week's when the location has no holiday week. Hours that run past midnight belong to the
/// day they open on, so the night before a Closed day still finishes.
/// </remarks>
public sealed class OpeningCalendar
{
    private readonly List<LocationOpeningHours> _usual;
    private readonly List<LocationOpeningHours> _holiday;
    private readonly List<RotaHoliday> _holidays;

    /// <param name="holidays">Must cover every date asked about, and the day before it.</param>
    public OpeningCalendar(IEnumerable<LocationOpeningHours> hours, IEnumerable<RotaHoliday> holidays)
    {
        List<LocationOpeningHours> valid = [.. hours
            .Where(x => x.IsActive && OpeningHoursRules.IsValid(x.OpensAt, x.ClosesAt))
            .OrderBy(x => x.OpensAt)];

        _usual = [.. valid.Where(x => x.Week == OpeningHoursWeek.Usual)];
        _holiday = [.. valid.Where(x => x.Week == OpeningHoursWeek.Holiday)];
        _holidays = [.. holidays];
    }

    /// <summary>False at a location nobody has set hours for. Each caller decides what that means.</summary>
    public bool HasHours => _usual.Count > 0 || _holiday.Count > 0;

    /// <summary>The day's hours in order of opening. None when it's closed.</summary>
    public IReadOnlyList<LocationOpeningHours> On(DateOnly date)
    {
        RotaHolidayDay day = RotaHolidayRules.For(_holidays, date);

        if (day.IsClosed)
        {
            return [];
        }

        List<LocationOpeningHours> week = day.IsSchoolHoliday && _holiday.Count > 0 ? _holiday : _usual;

        return [.. week.Where(x => x.DayOfWeek == date.DayOfWeek)];
    }

    /// <summary>OpensAt inclusive, ClosesAt exclusive, counting last night's hours past midnight.</summary>
    public bool IsOpen(DateTime venueLocal)
    {
        DateOnly today = DateOnly.FromDateTime(venueLocal);
        TimeOnly now = TimeOnly.FromDateTime(venueLocal);

        return On(today).Any(x => now >= x.OpensAt && (now < x.ClosesAt || RunsPastMidnight(x)))
            || On(today.AddDays(-1)).Any(x => RunsPastMidnight(x) && now < x.ClosesAt);
    }

    public bool IsClosedDay(DateOnly date) => ClosedDay(date) is not null;

    /// <summary>The holiday that shuts the location on this date, for its name.</summary>
    public RotaHoliday? ClosedDay(DateOnly date) => RotaHolidayRules.For(_holidays, date).Closed;

    private static bool RunsPastMidnight(LocationOpeningHours hours) => hours.ClosesAt <= hours.OpensAt;
}
