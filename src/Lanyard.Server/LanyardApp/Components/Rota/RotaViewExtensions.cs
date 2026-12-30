using Lanyard.App.Extensions;
using Lanyard.Application.Services.Home;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.App.Components.Rota;

/// <summary>What the phone rota's day, week and month all count the same way.</summary>
public static class RotaViewExtensions
{
    public static IEnumerable<DateOnly> Days(this RotaRangeView view) =>
        Enumerable.Range(0, view.To.DayNumber - view.From.DayNumber + 1).Select(view.From.AddDays);

    public static List<Shift> ShiftsOn(this RotaStaffRow row, DateOnly day) =>
        [.. row.Shifts.Where(x => x.LocalDate() == day)];

    // People, not shifts, and not anyone whose only shift that day has been removed.
    public static int PeopleOn(this RotaRangeView view, DateOnly day) =>
        view.Rows.Count(r => r.Shifts.Any(x => x.IsActive && x.LocalDate() == day));

    public static int OpenOn(this RotaRangeView view, DateOnly day) =>
        view.OpenShifts.Count(x => x.LocalDate() == day);

    // Positions in the company's order, then anything no longer in it, then no position at all.
    public static int PositionOrder(this RotaRangeView view, StaffPosition? position)
    {
        if (position is null)
        {
            return int.MaxValue;
        }

        int index = view.Positions.FindIndex(x => x.Id == position.Id);

        return index < 0 ? int.MaxValue - 1 : index;
    }

    public static Dictionary<string, HomeShortName> ShortNames(this RotaRangeView view) =>
        HomeDayRules.ShortNames(view.Rows.Select(x => (x.User.Id, x.User.FirstName ?? string.Empty, x.User.LastName ?? string.Empty, x.DisplayName)));

    // On shift on a day they've said they can't work, or have asked for off. Approved time off is
    // already one of the row's own warnings.
    public static bool HasClashOn(this RotaStaffRow row, DateOnly day) =>
        row.AskedOffOn(day) || row.CannotWorkShiftsOn(day).Count > 0;

    private static bool AskedOffOn(this RotaStaffRow row, DateOnly day) =>
        row.TimeOffOn(day) is { Status: TimeOffStatus.Pending } && row.Shifts.Any(x => x.IsActive && x.LocalDate() == day);

    // The times they've said they can't work that a shift that day really runs into.
    public static List<StaffAvailability> CannotWorkShiftsOn(this RotaStaffRow row, DateOnly day) =>
        [.. row.Shifts.Where(x => x.IsActive && x.LocalDate() == day)
            .Select(x => StaffAvailabilityRules.Conflict(row.Availability, x.StartUtc, x.EndUtc))
            .OfType<StaffAvailability>().Distinct()];

    // Everything a manager should know before publishing: the week's contract and under-18 warnings,
    // then missing training and clashes on the days shown.
    public static List<(string Who, string What)> WarningsFor(this RotaRangeView view, DateOnly week, IReadOnlyList<DateOnly> days) =>
        [.. view.Rows.SelectMany(row => row.Warnings.Where(x => x.WeekStart == week).Select(x => (row.DisplayName, x.Message))),
            .. view.Rows.SelectMany(row => view.TrainingAndClashes(row, days).Select(what => (row.DisplayName, what)))];

    public static List<string> WarningsFor(this RotaRangeView view, RotaStaffRow row, DateOnly week, IReadOnlyList<DateOnly> days) =>
        [.. row.Warnings.Where(x => x.WeekStart == week).Select(x => x.Message), .. view.TrainingAndClashes(row, days)];

    private static IEnumerable<string> TrainingAndClashes(this RotaRangeView view, RotaStaffRow row, IReadOnlyList<DateOnly> days)
    {
        foreach (TrainingGap gap in row.Shifts.Where(x => days.Contains(x.LocalDate())).SelectMany(view.TrainingGapsFor).DistinctBy(x => x.CourseName))
        {
            yield return $"Missing training: {gap.CourseName}.";
        }

        foreach (DateOnly day in days.Where(row.HasClashOn))
        {
            if (row.AskedOffOn(day))
            {
                yield return days.Count > 1 ? $"Has asked for {day.DayLabel()} off." : "Has asked for this day off.";
            }

            if (row.CannotWorkShiftsOn(day) is { Count: > 0 } cannot)
            {
                yield return $"Has said they can't work {cannot.Times()}{(days.Count > 1 ? $" on {day.DayLabel()}" : string.Empty)}.";
            }
        }
    }

    // How many marks RotaNameMarks draws. More than one needs a line of its own under the name.
    public static int MarkCount(this RotaStaffRow row, DateOnly week, bool clash, bool training) =>
        (row.IsYoungWorker ? 1 : 0) + (clash || row.Warnings.Any(x => x.WeekStart == week) ? 1 : 0) + (training ? 1 : 0);

    public static string Times(this IEnumerable<StaffAvailability> windows) => string.Join(", ", windows.Select(x => x.IsAllDay
        ? "all day"
        : $"{x.StartTime.ToString("HH:mm", RotaDisplayExtensions.Uk)}–{x.EndTime.ToString("HH:mm", RotaDisplayExtensions.Uk)}"));

    // In full, with anything they wrote, for hovering over.
    public static string Reason(this IEnumerable<StaffAvailability> windows) => "Has said they can't work " + string.Join("; ", windows.Select(x =>
        StaffAvailabilityRules.Describe(x) + (string.IsNullOrWhiteSpace(x.Notes) ? string.Empty : $" ({x.Notes})")));

    // "Bethany Sinclair" doesn't fit beside a day of shifts; "Bethany S" does, or as much of the
    // surname as tells two Bethanys apart.
    public static string FitName(this RotaStaffRow row, HomeShortName shortest, int longest)
    {
        string name = row.DisplayName;
        string first = row.User.FirstName?.Trim() ?? string.Empty;
        string last = row.User.LastName?.Trim() ?? string.Empty;

        return name.Length <= longest || first.Length == 0 || last.Length == 0 ? name
            : shortest.Suffix is null ? $"{first} {last[0]}" : shortest.ToString();
    }
}
