using Lanyard.App.Extensions;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.App.Components.Rota;

public enum ShiftCalendarDayKind
{
    None,
    Shift,
    Worked,
    Open
}

// One month of the My shifts calendar, in whole weeks from Monday, and what each day shows.
public sealed class ShiftCalendarMonth
{
    public required DateOnly FirstOfMonth { get; init; }
    public required IReadOnlyList<ShiftCalendarDay> Days { get; init; }

    public string Title => FirstOfMonth.ToString("MMMM yyyy", RotaFormat.Uk);

    // The day to open the month on: today, else the first one with something on it, else the 1st.
    public DateOnly FirstDayToShow =>
        Days.FirstOrDefault(x => x.InMonth && x.IsToday)?.Date
        ?? Days.FirstOrDefault(x => x.InMonth && x.Kind != ShiftCalendarDayKind.None)?.Date
        ?? FirstOfMonth;

    public ShiftCalendarDay Day(DateOnly date) => Days[date.DayNumber - Days[0].Date.DayNumber];

    public bool Contains(DateOnly date) => date >= Days[0].Date && date <= Days[^1].Date;

    // The first and last days drawn for a month, including the ends of the months either side.
    public static (DateOnly From, DateOnly To) Range(DateOnly month)
    {
        DateOnly first = new(month.Year, month.Month, 1);

        return (RotaTime.GetWeekStart(first), RotaTime.GetWeekStart(first.AddMonths(1).AddDays(-1)).AddDays(6));
    }

    public static ShiftCalendarMonth Build(DateOnly month, DateOnly today, IReadOnlyList<Shift> shifts,
        IReadOnlyList<TimeEntry> entries, IReadOnlyList<OpenShiftView> openShifts)
    {
        (DateOnly from, DateOnly to) = Range(month);

        ILookup<DateOnly, Shift> shiftsByDay = shifts.OrderBy(x => x.StartUtc).ToLookup(x => x.LocalDate());
        ILookup<DateOnly, TimeEntry> entriesByDay = entries.OrderBy(x => x.ClockInUtc).ToLookup(x => RotaTime.LocalDate(x.ClockInUtc));

        // One they can't work is explained under Open shifts; here it would only look like an offer.
        ILookup<DateOnly, OpenShiftView> openByDay = openShifts
            .Where(x => x.MyClaim is not null || x.NotEligibleReason is null)
            .OrderBy(x => x.Shift.StartUtc)
            .ToLookup(x => x.Shift.LocalDate());

        return new ShiftCalendarMonth
        {
            FirstOfMonth = new DateOnly(month.Year, month.Month, 1),
            Days = Enumerable.Range(0, to.DayNumber - from.DayNumber + 1)
                .Select(from.AddDays)
                .Select(x => new ShiftCalendarDay
                {
                    Date = x,
                    Today = today,
                    InMonth = x.Month == month.Month,
                    Shifts = shiftsByDay[x].ToList(),
                    Entries = entriesByDay[x].ToList(),
                    OpenShifts = openByDay[x].ToList()
                })
                .ToList()
        };
    }
}

public sealed class ShiftCalendarDay
{
    public required DateOnly Date { get; init; }
    public required DateOnly Today { get; init; }
    public required bool InMonth { get; init; }
    public required IReadOnlyList<Shift> Shifts { get; init; }
    public required IReadOnlyList<TimeEntry> Entries { get; init; }
    public required IReadOnlyList<OpenShiftView> OpenShifts { get; init; }

    public bool IsToday => Date == Today;
    public bool IsPast => Date < Today;

    // Once a day is over, the hours worked replace the shift that was planned. Someone who hasn't
    // clocked out (a night shift, or they forgot) has no hours yet, so the shift stays.
    public IReadOnlyList<Shift> ShiftsToShow => IsPast && Entries.Any(x => !x.IsOpen) ? [] : Shifts;

    public ShiftCalendarDayKind Kind =>
        ShiftsToShow.Count > 0 ? ShiftCalendarDayKind.Shift
        : Entries.Count > 0 ? ShiftCalendarDayKind.Worked
        : OpenShifts.Count > 0 ? ShiftCalendarDayKind.Open
        : ShiftCalendarDayKind.None;

    private decimal HoursWorked => Math.Round(Entries.Sum(x => x.ClockedHours ?? 0), 2);

    private bool OnlyOnTheClock => Entries.All(x => x.IsOpen);

    private bool Asked => OpenShifts.All(x => x.MyClaim is not null);

    // What fits under the number on a phone: "10–18", "8.1 h", "Open".
    public string? Label => Kind switch
    {
        ShiftCalendarDayKind.Shift => Shifts.Count == 1 ? Shifts[0].CompactTimeRange() : $"{Shifts.Count} shifts",
        ShiftCalendarDayKind.Worked => OnlyOnTheClock ? "Now" : RotaFormat.Hours(HoursWorked),
        ShiftCalendarDayKind.Open => Asked ? "Asked" : "Open",
        _ => null
    };

    // What a wider day adds to that: the position, "worked", or the open shift's times.
    public string? MoreLabel => Kind switch
    {
        ShiftCalendarDayKind.Shift => Shifts.Count == 1 ? Shifts[0].StaffPosition?.Name : null,
        ShiftCalendarDayKind.Worked => OnlyOnTheClock ? null : "worked",
        ShiftCalendarDayKind.Open => OpenShifts.Count == 1 ? OpenShifts[0].Shift.CompactTimeRange() : $"({OpenShifts.Count})",
        _ => null
    };

    public string Name => Date.ToString("dddd d MMMM", RotaFormat.Uk);

    // The whole day for a screen reader, which gets this instead of the short labels.
    public string ReadOut
    {
        get
        {
            List<string> parts = [Name];

            if (IsToday)
            {
                parts.Add("today");
            }

            parts.AddRange(ShiftsToShow.Select(x => $"shift {Spoken(x)}"));

            if (Entries.Count > 0)
            {
                parts.Add(OnlyOnTheClock ? "on the clock" : $"{HoursWorked.ToString("0.##", RotaFormat.Uk)} hours worked");
            }

            parts.AddRange(OpenShifts.Select(x => $"{(x.MyClaim is null ? "open shift" : "open shift you asked for")} {Spoken(x.Shift)}"));

            if (Kind == ShiftCalendarDayKind.None)
            {
                parts.Add("no shift");
            }

            return string.Join(", ", parts);
        }
    }

    private static string Spoken(Shift shift)
    {
        string times = $"{RotaFormat.LocalTime(shift.StartUtc)} to {RotaFormat.LocalTime(shift.EndUtc)}";

        return shift.StaffPosition?.Name is { Length: > 0 } position ? $"{times}, {position}" : times;
    }
}
