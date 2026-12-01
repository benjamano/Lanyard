using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Application.Services.Scheduling;

// One shift as the phone app keeps it for offline viewing. Everything is already formatted in venue
// time, so the offline page (which has no server and no time-zone data) only has to print it.
// Notes are left out on purpose, as in the calendar feed: they can be personal, and this copy sits
// on the device.
public sealed record SavedShift(
    Guid Id,
    DateTime StartUtc,
    DateTime EndUtc,
    string Date,
    string DayLabel,
    string TimeRange,
    string Position,
    string Location,
    int BreakMinutes,
    string PaidHours);

public sealed record SavedShiftsSnapshot(DateTime FetchedUtc, string FetchedLabel, int WeeksAhead, List<SavedShift> Shifts);

// What the phone app saves so someone can still see their shifts with no signal: their published
// shifts from the start of today for the same six weeks My Shifts shows. Read-only by design;
// nothing is ever queued to send later.
public static class SavedShifts
{
    public const int WeeksAhead = 6;

    // The same window as MyShiftsList: from the start of today (so a shift under way still shows)
    // to the start of the day six weeks on, in venue time.
    public static (DateTime FromUtc, DateTime ToUtc) Window(DateTime nowUtc)
    {
        DateOnly today = RotaTime.Today(nowUtc);

        return (RotaTime.StartOfDayUtc(today), RotaTime.StartOfDayUtc(today.AddDays(WeeksAhead * 7)));
    }

    public static SavedShiftsSnapshot Build(IEnumerable<Shift> shifts, DateTime nowUtc)
    {
        List<SavedShift> saved = shifts
            .OrderBy(s => s.StartUtc)
            .Select(s =>
            {
                DateOnly day = RotaTime.LocalDate(s.StartUtc);

                return new SavedShift(
                    s.Id,
                    DateTime.SpecifyKind(s.StartUtc, DateTimeKind.Utc),
                    DateTime.SpecifyKind(s.EndUtc, DateTimeKind.Utc),
                    day.ToString("yyyy-MM-dd", RotaFormat.Uk),
                    day.ToString("dddd d MMMM", RotaFormat.Uk),
                    RotaFormat.TimeRange(s.StartUtc, s.EndUtc),
                    s.StaffPosition?.Name ?? "Shift",
                    s.Location?.Name ?? "",
                    s.BreakMinutes,
                    RotaFormat.Hours(s.PaidHours));
            })
            .ToList();

        return new SavedShiftsSnapshot(
            DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc),
            RotaFormat.DayAndTime(nowUtc),
            WeeksAhead,
            saved);
    }
}
