using Lanyard.Infrastructure.DTO.Insights;
using Lanyard.Infrastructure.DTO.Scheduling;

namespace Lanyard.App.Components.Insights;

// What the typical-week heatmap shades by.
public enum InsightsMetric
{
    Games,
    Players,
    Staff,
    GamesPerStaffHour,
    PartyGames,
    ExpectedChildren,
    BookedPeople
}

// Labels and number formats shared by the Insights page and its dashboard widget.
public static class InsightsDisplay
{
    public static readonly DayOfWeek[] WeekOrder =
    [
        DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday,
        DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday
    ];

    public static string PageUrl(int? locationId, DateOnly? from = null, DateOnly? to = null)
    {
        List<string> query = [];

        if (locationId is int location)
        {
            query.Add($"location={location}");
        }

        if (from is DateOnly f)
        {
            query.Add($"from={f:yyyy-MM-dd}");
        }

        if (to is DateOnly t)
        {
            query.Add($"to={t:yyyy-MM-dd}");
        }

        return query.Count == 0 ? "/manage/insights" : $"/manage/insights?{string.Join('&', query)}";
    }

    // The party measures only mean something for a company using Parties, and the session one where
    // sessions are brought in.
    // Nor do the game ones at a venue with no laser games.
    public static List<InsightsMetric> MetricsFor(bool hasPartyData, bool hasSessionData, bool hasGames = true) =>
        [.. Enum.GetValues<InsightsMetric>()
            .Where(x => hasPartyData || x is not (InsightsMetric.PartyGames or InsightsMetric.ExpectedChildren))
            .Where(x => hasSessionData || x is not InsightsMetric.BookedPeople)
            .Where(x => hasGames || x is InsightsMetric.Staff or InsightsMetric.ExpectedChildren or InsightsMetric.BookedPeople)];

    public static string ShortDay(DayOfWeek day) => RotaFormat.Uk.DateTimeFormat.GetAbbreviatedDayName(day);

    public static string MetricLabel(InsightsMetric metric) => metric switch
    {
        InsightsMetric.Games => "Games",
        InsightsMetric.Players => "Players",
        InsightsMetric.Staff => "Staff on",
        InsightsMetric.GamesPerStaffHour => "Games per staff hour",
        InsightsMetric.PartyGames => "Party games",
        InsightsMetric.ExpectedChildren => "Party children",
        InsightsMetric.BookedPeople => "Booked into sessions",
        _ => metric.ToString()
    };

    public static decimal Value(InsightsCell cell, InsightsMetric metric) => metric switch
    {
        InsightsMetric.Games => cell.AverageGames,
        InsightsMetric.Players => cell.AveragePlayers,
        InsightsMetric.Staff => cell.AverageStaff,
        InsightsMetric.GamesPerStaffHour => cell.GamesPerStaffHour ?? 0,
        InsightsMetric.PartyGames => cell.AveragePartyGames,
        InsightsMetric.ExpectedChildren => cell.AverageExpectedChildren,
        InsightsMetric.BookedPeople => cell.AverageBookedPeople,
        _ => 0
    };

    // One decimal place, and no ".0" on whole numbers, so a grid of small values stays readable.
    public static string Format(decimal value) => Math.Round(value, 1).ToString("0.#", RotaFormat.Uk);

    // Dozens or hundreds, so whole numbers, but never 0 for a few.
    public static string People(decimal value) => value is > 0 and < 1 ? "<1" : Math.Round(value).ToString("#,0", RotaFormat.Uk);

    public static string Format(decimal? value, string whenMissing = "–") => value is decimal v ? Format(v) : whenMissing;

    // Rates always keep their decimal place: 1.0 and 1.4 games per staff hour are a real difference.
    public static string Ratio(decimal? value, string whenMissing = "–") =>
        value is decimal v ? Math.Round(v, 1).ToString("0.0", RotaFormat.Uk) : whenMissing;

    public static string Hours(decimal hours) => $"{Math.Round(hours, 1).ToString("#,0.#", RotaFormat.Uk)}h";

    public static bool IsFlagged(StaffingFlag flag) =>
        flag is StaffingFlag.Understaffed or StaffingFlag.Overstaffed or StaffingFlag.PartyHours or StaffingFlag.NoClockIns;

    // The classic look keeps the words it has always used.
    public static string FlagLabel(StaffingFlag flag, bool isNew) => flag switch
    {
        StaffingFlag.Understaffed => isNew ? "Short of staff" : "Busy for the staff on",
        StaffingFlag.Overstaffed => isNew ? "More staff than needed" : "Quiet for the staff on",
        StaffingFlag.NoClockIns => "No clock-ins",
        StaffingFlag.InsufficientData => "Not enough data yet",
        StaffingFlag.PartyHours => "Mostly parties",
        _ => "About as usual"
    };

    public static string ShortDate(DateOnly date) => date.ToString("d MMM", RotaFormat.Uk);

    // "5 – 11 Dec", or one date for a single day.
    public static string Period(DateOnly from, DateOnly to) =>
        from == to ? ShortDate(from)
        : from.Month == to.Month && from.Year == to.Year ? $"{from.Day} – {ShortDate(to)}"
        : $"{ShortDate(from)} – {ShortDate(to)}";

    // "8 – 10 Dec, 14 Dec": days next to each other joined, and a long list cut short.
    public static string DateList(IReadOnlyCollection<DateOnly> days)
    {
        const int most = 3;
        List<(DateOnly From, DateOnly To)> runs = [];

        foreach (DateOnly day in days.Distinct().Order())
        {
            if (runs.Count > 0 && runs[^1].To.AddDays(1) == day)
            {
                runs[^1] = (runs[^1].From, day);
            }
            else
            {
                runs.Add((day, day));
            }
        }

        int rest = runs.Skip(most).Sum(x => x.To.DayNumber - x.From.DayNumber + 1);
        string listed = string.Join(", ", runs.Take(most).Select(x => Period(x.From, x.To)));

        return rest == 0 ? listed : $"{listed} and {rest} more {(rest == 1 ? "day" : "days")}";
    }

    // What the period is set against, e.g. "the 4 weeks before". Only whole weeks run straight on
    // from the period before; anything else is matched to the same weekdays.
    public static string BeforeText(DateOnly from, DateOnly to, int weeksBack)
    {
        bool isWholeWeeks = (to.DayNumber - from.DayNumber + 1) % 7 == 0;

        return (isWholeWeeks, weeksBack) switch
        {
            (true, 1) => "the week before",
            (true, _) => $"the {weeksBack} weeks before",
            (false, 1) => "the same days a week earlier",
            _ => $"the same days {weeksBack} weeks earlier"
        };
    }

    // "Saturday 14:00 – 17:00"
    public static string BlockName(InsightsBlock block) =>
        $"{RotaFormat.Uk.DateTimeFormat.GetDayName(block.Day)} {block.FromHour:00}:00 – {block.ToHour % 24:00}:00";

    // The top of a chart's scale: the next round even number up, so the line halfway is a whole number too.
    public static int ScaleTop(decimal highest)
    {
        int size = 1;

        while (size * 10 < highest)
        {
            size *= 10;
        }

        return new[] { 2, 4, 6, 8, 10 }.Select(x => x * size).First(x => x >= highest);
    }

    // "Usually 5 weeks ahead"
    public static string LeadTime(int days) =>
        days == 0 ? "Usually on the day"
        : days < 14 ? $"Usually {days} {(days == 1 ? "day" : "days")} ahead"
        : $"Usually {Math.Round(days / 7m, MidpointRounding.AwayFromZero)} weeks ahead";

    public static string Pounds(decimal value) => $"£{Math.Round(value, MidpointRounding.AwayFromZero).ToString("#,0", RotaFormat.Uk)}";

    // For svg positions, which need a full stop whatever the culture.
    public static string Percent(decimal value) => $"{Math.Round(value, 3).ToString(System.Globalization.CultureInfo.InvariantCulture)}%";

    public static string CellName(InsightsCell cell) =>
        $"{RotaFormat.Uk.DateTimeFormat.GetDayName(cell.Day)}s {cell.Hour:00}:00";

    // The hover text for a heatmap cell, and the line in the "hours to look at" list.
    public static string Describe(InsightsCell cell, bool isNew)
    {
        string staff = cell.ClockedHours > 0 ? $"{Format(cell.AverageStaff)} staff on" : "nobody clocked in";
        string rate = cell.GamesPerStaffHour is decimal r ? $", {Ratio(r)} games per staff hour" : string.Empty;
        string flag = IsFlagged(cell.Flag) ? $". {FlagLabel(cell.Flag, isNew)}" : string.Empty;
        string weeks = cell.Samples == 1 ? "1 week" : $"{cell.Samples} weeks";
        string parties = cell.PartySamples == 0 ? string.Empty
            : $". A party on {cell.PartySamples} of {cell.Samples} weeks, {Format(cell.AveragePartyGames)} party games and {Format(cell.AverageExpectedChildren)} children on average";
        string sessions = cell.BookedPeople == 0 ? string.Empty : $". {People(cell.AverageBookedPeople)} booked into sessions on average";

        return $"{CellName(cell)}: {Format(cell.AverageGames)} games, {Format(cell.AveragePlayers)} players, {staff}{rate} (average of {weeks}){parties}{sessions}{flag}";
    }
}
