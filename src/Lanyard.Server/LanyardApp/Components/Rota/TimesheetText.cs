using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.App.Components.Rota;

/// <summary>Clocked time in words, for the Timesheets page.</summary>
public static class TimesheetText
{
    // A couple of minutes either side of the start and end is people queuing at the terminal.
    private const int IgnoredMinutes = 2;

    // Staying on is only worth a manager's look once it's a quarter of an hour.
    private const int OverRotaMinutes = 15;

    // "45 min", "8 h", "10 h 15 min".
    public static string Duration(int minutes) => (minutes / 60, minutes % 60) switch
    {
        (0, int m) => $"{m} min",
        (int h, 0) => $"{h} h",
        (int h, int m) => $"{h} h {m} min"
    };

    public static string Duration(decimal hours) => Duration((int)Math.Round(hours * 60));

    // "12 min late, left 2 h 4 min early", or null when the times match the rota. Someone who clocks out
    // for a break has two entries on one shift: the first says if they were late, the last if they left early.
    public static string? LateOrEarly(TimesheetLine line, IReadOnlyList<TimesheetLine> personLines)
    {
        if (line.Entry is not TimeEntry entry || line.Shift is not Shift shift)
        {
            return null;
        }

        List<string> notes = [];
        int lateMinutes = Minutes(entry.ClockInUtc - shift.StartUtc);

        if (lateMinutes > IgnoredMinutes && !OnSameShift(line, personLines).Any(x => x.ClockInUtc < entry.ClockInUtc))
        {
            notes.Add($"{Duration(lateMinutes)} late");
        }

        if (entry.ClockOutUtc is DateTime outUtc && Minutes(shift.EndUtc - outUtc) is int earlyMinutes and > IgnoredMinutes
            && IsLastOnShift(line, personLines))
        {
            notes.Add($"left {Duration(earlyMinutes)} early");
        }

        return notes.Count == 0 ? null : string.Join(", ", notes);
    }

    // The same, and how long someone stayed after their shift ended.
    public static string? Difference(TimesheetLine line, IReadOnlyList<TimesheetLine> personLines)
    {
        string? lateOrEarly = LateOrEarly(line, personLines);

        if (line.Entry?.ClockOutUtc is not DateTime outUtc || line.Shift is not Shift shift
            || Minutes(outUtc - shift.EndUtc) is not (int overMinutes and >= OverRotaMinutes)
            || !IsLastOnShift(line, personLines))
        {
            return lateOrEarly;
        }

        string over = $"{Duration(overMinutes)} over";

        return lateOrEarly is null ? over : $"{lateOrEarly}, {over}";
    }

    // The clocked times on their own line: "12:01–20:06", "On the clock since 09:58", "No clock-in".
    public static string Clocked(TimesheetLine line, DateTime nowUtc) => line.Entry switch
    {
        null => line.IsMissed(nowUtc) ? "No clock-in" : "Not clocked in yet",
        { ClockOutUtc: DateTime outUtc } entry => RotaFormat.TimeRange(entry.ClockInUtc, outUtc),
        TimeEntry entry => $"On the clock since {RotaFormat.LocalTime(entry.ClockInUtc)}"
    };

    private static IEnumerable<TimeEntry> OnSameShift(TimesheetLine line, IReadOnlyList<TimesheetLine> personLines) =>
        personLines.Where(x => x.Entry is not null && x.Shift?.Id == line.Shift?.Id).Select(x => x.Entry!);

    private static bool IsLastOnShift(TimesheetLine line, IReadOnlyList<TimesheetLine> personLines) =>
        !OnSameShift(line, personLines).Any(x => x.ClockInUtc > line.Entry!.ClockInUtc);

    private static int Minutes(TimeSpan span) => (int)Math.Round(span.TotalMinutes);
}
