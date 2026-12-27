using Lanyard.Infrastructure.DTO.Home;
using Lanyard.Infrastructure.DTO.OperationsAlerts;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Application.Services.Home;

// The stretch of time a day board covers, in whole hours.
public sealed record HomeWindow(DateTime StartUtc, DateTime EndUtc)
{
    public double Minutes => (EndUtc - StartUtc).TotalMinutes;

    public double Percent(DateTime utc) => Math.Clamp((utc - StartUtc).TotalMinutes / Minutes * 100, 0, 100);

    public bool Contains(DateTime utc) => utc >= StartUtc && utc <= EndUtc;

    public IEnumerable<DateTime> Hours
    {
        get
        {
            for (DateTime hour = StartUtc; hour <= EndUtc; hour = hour.AddHours(1))
            {
                yield return hour;
            }
        }
    }
}

// One line (or, on a phone, one column) of the board: a person with the shifts they have in one
// position that day, or a shift nobody is on. Someone who changes position has a line for each.
public sealed record HomeRow(string Key, string Position, int PositionOrder, IReadOnlyList<HomeShift> Shifts, HomeGap? Gap)
{
    public DateTime StartUtc => Gap?.StartUtc ?? Shifts[0].StartUtc;
    public string? UserId => Gap is null ? Shifts[0].UserId : null;
    public string Name => Gap is null ? Shifts[0].Name : "Nobody on";
}

// Everyone in one position, for days with too many people for a column each.
public sealed record HomePositionGroup(string Position, IReadOnlyList<HomeRow> Rows, IReadOnlyList<HomeHeadcount> Headcounts);

public sealed record HomeHeadcount(DateTime StartUtc, DateTime EndUtc, int Count);

// A name short enough for a column heading. Suffix is only there to tell two people apart, and must
// never be the part that gets cut off.
public sealed record HomeShortName(string First, string? Suffix)
{
    public override string ToString() => Suffix is null ? First : $"{First} {Suffix}";
}

public sealed record HomeLane<T>(T Item, int Lane, int LaneCount);

public static class HomeDayRules
{
    public const string NoPosition = "No position";

    // More rows than this and a phone shows one column per position instead of one per person.
    public const int MaxPersonColumns = 10;

    // How far ahead of its due time an unfinished checklist starts to stand out.
    private const int ChecklistWarningMinutes = 60;

    private static readonly TimeSpan _shortestWindow = TimeSpan.FromHours(4);

    // ---- Opening hours ---------------------------------------------------------------------------

    public static (DateTime OpensUtc, DateTime ClosesUtc)? HoursOn(DateOnly day, IEnumerable<LocationOpeningHours> hours, IEnumerable<RotaHoliday> holidays)
    {
        if (RotaHolidayRules.For(holidays, day).IsClosed)
        {
            return null;
        }

        List<(DateTime Opens, DateTime Closes)> windows = Valid(hours)
            .Where(x => x.DayOfWeek == day.DayOfWeek)
            .Select(x => (RotaTime.ToUtc(day, x.OpensAt), RotaTime.ToUtc(x.ClosesAt <= x.OpensAt ? day.AddDays(1) : day, x.ClosesAt)))
            .ToList();

        return windows.Count == 0 ? null : (windows.Min(x => x.Opens), windows.Max(x => x.Closes));
    }

    public static HomeOpening OpeningOn(DateOnly day, IReadOnlyCollection<LocationOpeningHours> hours, IReadOnlyCollection<RotaHoliday> holidays, int lookAheadDays = 14)
    {
        (DateTime OpensUtc, DateTime ClosesUtc)? today = HoursOn(day, hours, holidays);
        DateTime? next = Enumerable.Range(1, lookAheadDays)
            .Select(x => HoursOn(day.AddDays(x), hours, holidays)?.OpensUtc)
            .FirstOrDefault(x => x is not null);

        return new HomeOpening(Valid(hours).Any(), today?.OpensUtc, today?.ClosesUtc, next);
    }

    // A location that closes after midnight is still on yesterday's day until it does.
    public static DateOnly CurrentDay(DateTime nowUtc, IEnumerable<LocationOpeningHours> hours, IEnumerable<RotaHoliday> holidays)
    {
        DateOnly today = RotaTime.Today(nowUtc);
        return HoursOn(today.AddDays(-1), hours, holidays)?.ClosesUtc > nowUtc ? today.AddDays(-1) : today;
    }

    public static string DescribeOpening(HomeOpening opening, DateTime nowUtc)
    {
        if (opening.OpensUtc is DateTime opens && opening.ClosesUtc is DateTime closes)
        {
            return nowUtc < opens ? $"Opens at {RotaFormat.LocalTime(opens)}"
                : nowUtc < closes ? $"Open until {RotaFormat.LocalTime(closes)}"
                : $"Closed at {RotaFormat.LocalTime(closes)}";
        }

        if (!opening.HoursSet)
        {
            return "Opening hours not set";
        }

        return opening.NextOpensUtc is DateTime next
            ? $"Closed today. Opens {DayPhrase(RotaTime.LocalDate(next), RotaTime.Today(nowUtc))} at {RotaFormat.LocalTime(next)}"
            : "Closed today";
    }

    // "tomorrow", "on Friday", "on Friday 22 January".
    public static string DayPhrase(DateOnly day, DateOnly today) => (day.DayNumber - today.DayNumber) switch
    {
        0 => "today",
        1 => "tomorrow",
        < 7 => $"on {day.ToString("dddd", RotaFormat.Uk)}",
        _ => $"on {day.ToString("dddd d MMMM", RotaFormat.Uk)}"
    };

    // ---- The board -------------------------------------------------------------------------------

    // Opening hours, stretched to fit anything outside them, in whole hours.
    public static HomeWindow Window(HomeBoard board)
    {
        List<DateTime> starts = [.. board.Shifts.Select(x => x.StartUtc), .. board.Gaps.Select(x => x.StartUtc),
            .. board.Parties.Select(x => x.StartUtc), .. board.Games.Select(x => x.StartUtc), .. board.Checklists.Select(x => x.DueUtc)];
        List<DateTime> ends = [.. board.Shifts.Select(x => x.EndUtc), .. board.Gaps.Select(x => x.EndUtc),
            .. board.Parties.Select(x => x.EndUtc), .. board.Games.Select(x => x.EndUtc), .. board.Checklists.Select(x => x.DueUtc)];

        if (board.OpensUtc is DateTime opens && board.ClosesUtc is DateTime closes)
        {
            starts.Add(opens);
            ends.Add(closes);
        }

        DateTime start = starts.Count == 0 ? RotaTime.ToUtc(board.Date, new TimeOnly(9, 0)) : FloorHour(starts.Min());
        DateTime end = ends.Count == 0 ? start + _shortestWindow : CeilingHour(ends.Max());

        return new HomeWindow(start, end - start < _shortestWindow ? start + _shortestWindow : end);
    }

    // People and gaps together, in the company's own position order, then by when they start.
    public static List<HomeRow> Rows(HomeBoard board)
    {
        IEnumerable<HomeRow> people = board.Shifts
            .GroupBy(x => (x.UserId, x.Position))
            .Select(x => x.OrderBy(s => s.StartUtc).ToList())
            .Select(x => new HomeRow($"{x[0].UserId}|{x[0].Position}", x[0].Position, x[0].PositionOrder, x, null));

        IEnumerable<HomeRow> gaps = board.Gaps
            .Select(x => new HomeRow(x.ShiftId.ToString(), x.Position, x.PositionOrder, [], x));

        return [.. people.Concat(gaps)
            .OrderBy(x => x.PositionOrder)
            .ThenBy(x => x.Position)
            .ThenBy(x => x.StartUtc)
            .ThenBy(x => x.Name)];
    }

    public static List<HomePositionGroup> Groups(IEnumerable<HomeRow> rows) =>
        [.. rows.GroupBy(x => x.Position).Select(x => new HomePositionGroup(x.Key, [.. x], Headcounts(x.SelectMany(r => r.Shifts))))];

    // How many people are on, as the stretches between one change and the next. Stretches with
    // nobody on are left out.
    public static List<HomeHeadcount> Headcounts(IEnumerable<HomeShift> shifts)
    {
        List<HomeShift> all = [.. shifts];
        List<DateTime> changes = [.. all.SelectMany(x => new[] { x.StartUtc, x.EndUtc }).Distinct().Order()];
        List<HomeHeadcount> result = [];

        for (int i = 0; i < changes.Count - 1; i++)
        {
            int count = all.Where(x => x.StartUtc <= changes[i] && x.EndUtc > changes[i]).Select(x => x.UserId).Distinct().Count();

            if (count == 0)
            {
                continue;
            }

            if (result.Count > 0 && result[^1].Count == count && result[^1].EndUtc == changes[i])
            {
                result[^1] = result[^1] with { EndUtc = changes[i + 1] };
            }
            else
            {
                result.Add(new HomeHeadcount(changes[i], changes[i + 1], count));
            }
        }

        return result;
    }

    // Things that overlap go side by side; things that don't take the full width.
    public static List<HomeLane<T>> Lanes<T>(IEnumerable<T> items, Func<T, DateTime> start, Func<T, DateTime> end)
    {
        List<HomeLane<T>> result = [];
        List<(T Item, int Lane)> cluster = [];
        List<DateTime> laneEnds = [];

        void Close()
        {
            result.AddRange(cluster.Select(x => new HomeLane<T>(x.Item, x.Lane, laneEnds.Count)));
            cluster.Clear();
            laneEnds.Clear();
        }

        foreach (T item in items.OrderBy(start).ThenBy(end))
        {
            if (laneEnds.Count > 0 && laneEnds.All(x => x <= start(item)))
            {
                Close();
            }

            int lane = laneEnds.FindIndex(x => x <= start(item));

            if (lane < 0)
            {
                lane = laneEnds.Count;
                laneEnds.Add(end(item));
            }
            else
            {
                laneEnds[lane] = end(item);
            }

            cluster.Add((item, lane));
        }

        Close();
        return result;
    }

    // First names, with just enough of the surname added where two people share one.
    public static Dictionary<string, HomeShortName> ShortNames(IEnumerable<(string Key, string First, string Last, string Full)> people)
    {
        Dictionary<string, HomeShortName> result = [];

        foreach (IGrouping<string, (string Key, string First, string Last, string Full)> same in people
            .DistinctBy(x => x.Key)
            .Select(x => (x.Key, First: x.First.Trim(), Last: x.Last.Trim(), x.Full))
            .GroupBy(x => x.First, StringComparer.OrdinalIgnoreCase))
        {
            List<(string Key, string First, string Last, string Full)> group = [.. same];

            foreach ((string key, string first, string last, string full) in group)
            {
                if (first.Length == 0)
                {
                    result[key] = new HomeShortName(full, null);
                    continue;
                }

                if (group.Count == 1 || last.Length == 0)
                {
                    result[key] = new HomeShortName(first, null);
                    continue;
                }

                List<string> others = [.. group.Where(x => x.Key != key).Select(x => x.Last)];
                int length = 1;

                while (length < last.Length && others.Any(x => x.StartsWith(last[..length], StringComparison.OrdinalIgnoreCase)))
                {
                    length++;
                }

                result[key] = new HomeShortName(first, last[..length]);
            }
        }

        return result;
    }

    // ---- What needs attention at a given moment --------------------------------------------------

    public static bool IsLate(HomeShift shift, HomeBoard board, DateTime nowUtc) =>
        board.LateAfterMinutes is int minutes
        && !shift.HasClockedIn
        && nowUtc >= shift.StartUtc.AddMinutes(minutes)
        && nowUtc < shift.EndUtc;

    public static bool NeedsCover(HomeGap gap, DateTime nowUtc) => gap.EndUtc > nowUtc;

    public static bool NeedsDoing(HomeChecklist checklist, DateTime nowUtc) =>
        !checklist.IsDone && checklist.DueUtc <= nowUtc.AddMinutes(ChecklistWarningMinutes);

    // Whether the board is already pointing out what this alert is about. A no-show whose shift has
    // ended, or yesterday's checklist, isn't on it any more and still needs somebody.
    public static bool IsOnBoard(OperationsAlertView alert, HomeBoard board, DateTime nowUtc) => alert.Type switch
    {
        OperationsAlertType.MissedClockIn => board.Shifts.Any(x => x.Name == alert.SubjectName && alert.RaisedAtUtc >= x.StartUtc && IsLate(x, board, nowUtc)),
        OperationsAlertType.ChecklistMissed => board.Checklists.Any(x => alert.Title.StartsWith(x.Name, StringComparison.Ordinal) && alert.RaisedAtUtc >= x.DueUtc && NeedsDoing(x, nowUtc)),
        _ => false
    };

    public static string? AskedText(HomeGap gap) => gap.AskedBy.Count switch
    {
        0 => null,
        1 => $"{gap.AskedBy[0]} has asked for it",
        _ => $"{gap.AskedBy.Count} people have asked for it"
    };

    private static IEnumerable<LocationOpeningHours> Valid(IEnumerable<LocationOpeningHours> hours) =>
        hours.Where(x => x.IsActive && OpeningHoursRules.IsValid(x.OpensAt, x.ClosesAt));

    // Venue time is always a whole number of hours from UTC, so an hour in one is an hour in the other.
    private static DateTime FloorHour(DateTime utc) => utc.AddTicks(-(utc.Ticks % TimeSpan.TicksPerHour));

    private static DateTime CeilingHour(DateTime utc) => FloorHour(utc) == utc ? utc : FloorHour(utc).AddHours(1);
}
