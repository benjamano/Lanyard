using Lanyard.App.Extensions;
using Lanyard.Infrastructure.DTO.Scheduling;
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

    // "Bethany Sinclair" doesn't fit beside a day of shifts; "Bethany S" does.
    public static string FitName(this RotaStaffRow row, int longest)
    {
        string name = row.DisplayName;
        string first = row.User.FirstName?.Trim() ?? string.Empty;
        string last = row.User.LastName?.Trim() ?? string.Empty;

        return name.Length <= longest || first.Length == 0 || last.Length == 0 ? name : $"{first} {last[0]}";
    }
}
