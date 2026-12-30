using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;

namespace Lanyard.Application.Services.Home;

public enum HomeHeadlineKind
{
    StillClockedIn,
    OnShift,
    LaterToday,
    TrainingOverdue,
    NextShift,
    ClockedInWithoutShift,
    NoShifts,
    // The location has no rota and nothing is overdue, so the day is all there is to say.
    JustToday
}

// Shift is the one the headline is about, and the one whose colleagues are listed.
public sealed record HomeHeadline(HomeHeadlineKind Kind, string Title, IReadOnlyList<string> Lines, PublishedShift? Shift = null);

public sealed record HomeOverdueCourse(Guid AssignmentId, string Name, DateTime? DueUtc);

public sealed record HomeWordsPlace(double Left, bool IsOutside);

public static class HomeStaffRules
{
    // A course is due on a day, kept as that day's last moment in UTC. Changing it to venue time would show the day after all summer.
    public static string TrainingDue(DateTime dueUtc) => $"Due {dueUtc.ToString("d MMMM", RotaFormat.Uk)}";

    // The one thing a member of staff most needs to know when they open the app.
    public static HomeHeadline Headline(
        DateTime nowUtc, bool showsShifts, IReadOnlyList<PublishedShift> shifts, DateTime? clockedInSinceUtc, HomeOverdueCourse? overdue, string dateText)
    {
        DateOnly today = RotaTime.Today(nowUtc);
        List<PublishedShift> ordered = showsShifts ? [.. shifts.OrderBy(x => x.StartUtc)] : [];
        PublishedShift? current = ordered.FirstOrDefault(x => x.StartUtc <= nowUtc && x.EndUtc > nowUtc);
        PublishedShift? next = ordered.FirstOrDefault(x => x.StartUtc > nowUtc);
        bool nextIsToday = next is not null && RotaTime.LocalDate(next.StartUtc) == today;
        string? clockedIn = showsShifts && clockedInSinceUtc is DateTime since ? $"Clocked in at {RotaFormat.LocalTime(since)}" : null;

        if (current is not null)
        {
            return new HomeHeadline(HomeHeadlineKind.OnShift, $"You finish in {Length(current.EndUtc - nowUtc)}", [clockedIn ?? Describe(current)], current);
        }

        // Someone who clocks in early for a second shift hasn't forgotten to clock out of the first.
        if (clockedIn is not null && ordered.LastOrDefault(x => x.EndUtc <= nowUtc && x.EndUtc > clockedInSinceUtc) is PublishedShift ended)
        {
            return new HomeHeadline(HomeHeadlineKind.StillClockedIn, "You are still clocked in",
                [$"{clockedIn}, shift ended at {RotaFormat.LocalTime(ended.EndUtc)}", "Clock out at a clock-in terminal"]);
        }

        if (nextIsToday)
        {
            return new HomeHeadline(HomeHeadlineKind.LaterToday, $"You start in {Length(next!.StartUtc - nowUtc)}", [clockedIn ?? Describe(next)], next);
        }

        if (clockedIn is not null)
        {
            return new HomeHeadline(HomeHeadlineKind.ClockedInWithoutShift, "You are clocked in", [clockedIn]);
        }

        if (overdue is not null)
        {
            return new HomeHeadline(HomeHeadlineKind.TrainingOverdue, $"{overdue.Name} is overdue",
                overdue.DueUtc is DateTime due ? [TrainingDue(due)] : []);
        }

        if (next is not null)
        {
            string day = HomeDayRules.DayPhrase(RotaTime.LocalDate(next.StartUtc), today);
            return new HomeHeadline(HomeHeadlineKind.NextShift, $"Next shift {day} at {RotaFormat.LocalTime(next.StartUtc)}",
                [$"Finishes at {RotaFormat.LocalTime(next.EndUtc)}{(next.PositionName is null ? "" : $", {next.PositionName}")}"], next);
        }

        return showsShifts
            ? new HomeHeadline(HomeHeadlineKind.NoShifts, "No shifts coming up", [])
            : new HomeHeadline(HomeHeadlineKind.JustToday, dateText, []);
    }

    // Where a bar's times go, in percent of the track, for words that are this wide. They start with
    // the bar unless the line for the time would run through them; then they go after the line, or
    // beside the bar if it has no room for them.
    public static HomeWordsPlace PlaceWords(double barStart, double barEnd, double? now, double words)
    {
        bool isFree(double left) => now is not double line || line <= left || line >= left + words;

        if (barEnd - barStart >= words && isFree(barStart))
        {
            return new HomeWordsPlace(barStart, IsOutside: false);
        }

        if (now is double at && at > barStart && barEnd - at >= words)
        {
            return new HomeWordsPlace(at, IsOutside: false);
        }

        if (barStart >= words && isFree(barStart - words))
        {
            return new HomeWordsPlace(barStart - words, IsOutside: true);
        }

        if (barEnd + words <= 100 && isFree(barEnd))
        {
            return new HomeWordsPlace(barEnd, IsOutside: true);
        }

        return new HomeWordsPlace(barStart, IsOutside: false);
    }

    // "2 h 36 min", "45 min", "3 h". Rounded up, so it never says 0 while there's time left.
    public static string Length(TimeSpan time)
    {
        int minutes = Math.Max(1, (int)Math.Ceiling(time.TotalMinutes));
        int hours = minutes / 60;
        minutes %= 60;

        return hours == 0 ? $"{minutes} min" : minutes == 0 ? $"{hours} h" : $"{hours} h {minutes} min";
    }

    public static string Describe(PublishedShift shift) =>
        $"{RotaFormat.TimeRange(shift.StartUtc, shift.EndUtc)}{(shift.PositionName is null ? "" : $", {shift.PositionName}")}";
}
