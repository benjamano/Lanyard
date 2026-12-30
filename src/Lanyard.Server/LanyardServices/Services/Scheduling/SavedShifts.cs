using Lanyard.Infrastructure.Branding;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;

namespace Lanyard.Application.Services.Scheduling;

// A shift as last published to the person (IRotaService.GetPublishedShiftsForUserAsync).
public sealed record PublishedShift(
    Guid Id,
    DateTime StartUtc,
    DateTime EndUtc,
    int BreakMinutes,
    string? PositionName,
    int? PositionColorIndex,
    string? LocationName)
{
    public decimal PaidHours => Math.Max(0m, (decimal)(EndUtc - StartUtc).TotalMinutes - BreakMinutes) / 60m;
}

// One shift as the phone app keeps it for offline viewing, laid out like a My Shifts card. Dates
// and times are already formatted in venue time, because the offline page has no server and no
// time-zone data and only has to print them. The colours are the position's palette colours for
// each theme, as on the rota. Notes are left out on purpose, as in the calendar feed: they can be
// personal, and this copy sits on the device.
public sealed record SavedShift(
    Guid Id,
    DateTime StartUtc,
    DateTime EndUtc,
    string Date,
    string WeekStart,
    string WeekOfLabel,
    string Weekday,
    int Day,
    string Month,
    string TimeRange,
    string Position,
    string Location,
    int BreakMinutes,
    decimal PaidHours,
    string ColourLight,
    string ColourDark);

public sealed record SavedShiftsSnapshot(DateTime FetchedUtc, string FetchedLabel, int WeeksAhead, List<SavedShift> Shifts);

// What the phone app saves so someone can still see their shifts with no signal: their published
// shifts from the start of today for the same six weeks My Shifts shows. Read-only by design;
// nothing is ever queued to send later.
public static class SavedShifts
{
    public const int WeeksAhead = 6;

    // A shift with no position gets the same neutral grey as on the rota (PositionColours).
    private const string NoPositionLight = "#8a8886";
    private const string NoPositionDark = "#a19f9d";

    // The same window as MyShiftsList: from the start of today (so a shift under way still shows)
    // to the start of the day six weeks on, in venue time.
    public static (DateTime FromUtc, DateTime ToUtc) Window(DateTime nowUtc)
    {
        DateOnly today = RotaTime.Today(nowUtc);

        return (RotaTime.StartOfDayUtc(today), RotaTime.StartOfDayUtc(today.AddDays(WeeksAhead * 7)));
    }

    public static SavedShiftsSnapshot Build(IEnumerable<PublishedShift> shifts, DateTime nowUtc)
    {
        List<SavedShift> saved = shifts
            .OrderBy(s => s.StartUtc)
            .Select(s =>
            {
                DateOnly day = RotaTime.LocalDate(s.StartUtc);
                DateOnly weekStart = RotaTime.GetWeekStart(day);

                return new SavedShift(
                    s.Id,
                    DateTime.SpecifyKind(s.StartUtc, DateTimeKind.Utc),
                    DateTime.SpecifyKind(s.EndUtc, DateTimeKind.Utc),
                    day.ToString("yyyy-MM-dd", RotaFormat.Uk),
                    weekStart.ToString("yyyy-MM-dd", RotaFormat.Uk),
                    $"Week of {weekStart.ToString("d MMMM", RotaFormat.Uk)}",
                    day.ToString("ddd", RotaFormat.Uk),
                    day.Day,
                    day.ToString("MMM", RotaFormat.Uk),
                    RotaFormat.TimeRange(s.StartUtc, s.EndUtc),
                    s.PositionName ?? "Shift",
                    s.LocationName ?? "work",
                    s.BreakMinutes,
                    decimal.Round(s.PaidHours, 2),
                    s.PositionColorIndex is int light ? Palette(BrandConstants.ChartCategoricalLight, light) : NoPositionLight,
                    s.PositionColorIndex is int dark ? Palette(BrandConstants.ChartCategoricalDark, dark) : NoPositionDark);
            })
            .ToList();

        return new SavedShiftsSnapshot(
            DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc),
            RotaFormat.DayAndTime(nowUtc),
            WeeksAhead,
            saved);
    }

    private static string Palette(string[] palette, int index) => palette[((index % palette.Length) + palette.Length) % palette.Length];
}
