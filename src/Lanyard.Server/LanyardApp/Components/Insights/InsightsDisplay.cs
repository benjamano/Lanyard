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
    ExpectedChildren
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

    // The party measures only mean something for a company using Parties.
    public static List<InsightsMetric> MetricsFor(bool hasPartyData) =>
        [.. Enum.GetValues<InsightsMetric>().Where(x => hasPartyData || x is not (InsightsMetric.PartyGames or InsightsMetric.ExpectedChildren))];

    public static string ShortDay(DayOfWeek day) => RotaFormat.Uk.DateTimeFormat.GetAbbreviatedDayName(day);

    public static string MetricLabel(InsightsMetric metric) => metric switch
    {
        InsightsMetric.Games => "Games",
        InsightsMetric.Players => "Players",
        InsightsMetric.Staff => "Staff on",
        InsightsMetric.GamesPerStaffHour => "Games per staff hour",
        InsightsMetric.PartyGames => "Party games",
        InsightsMetric.ExpectedChildren => "Party children",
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
        _ => 0
    };

    // One decimal place, and no ".0" on whole numbers, so a grid of small values stays readable.
    public static string Format(decimal value) => Math.Round(value, 1).ToString("0.#", RotaFormat.Uk);

    public static string Format(decimal? value, string whenMissing = "–") => value is decimal v ? Format(v) : whenMissing;

    // Rates always keep their decimal place: 1.0 and 1.4 games per staff hour are a real difference.
    public static string Ratio(decimal? value, string whenMissing = "–") =>
        value is decimal v ? Math.Round(v, 1).ToString("0.0", RotaFormat.Uk) : whenMissing;

    public static string Hours(decimal hours) => $"{Math.Round(hours, 1).ToString("#,0.#", RotaFormat.Uk)}h";

    public static bool IsFlagged(StaffingFlag flag) =>
        flag is StaffingFlag.Understaffed or StaffingFlag.Overstaffed or StaffingFlag.PartyHours;

    public static string FlagLabel(StaffingFlag flag) => flag switch
    {
        StaffingFlag.Understaffed => "Busy for the staff on",
        StaffingFlag.Overstaffed => "Quiet for the staff on",
        StaffingFlag.InsufficientData => "Not enough data yet",
        StaffingFlag.PartyHours => "Mostly parties",
        _ => "About as usual"
    };

    public static string CellName(InsightsCell cell) =>
        $"{RotaFormat.Uk.DateTimeFormat.GetDayName(cell.Day)}s {cell.Hour:00}:00";

    // The hover text for a heatmap cell, and the line in the "hours to look at" list.
    public static string Describe(InsightsCell cell)
    {
        string staff = cell.ClockedHours > 0 ? $"{Format(cell.AverageStaff)} staff on" : "nobody clocked in";
        string rate = cell.GamesPerStaffHour is decimal r ? $", {Ratio(r)} games per staff hour" : string.Empty;
        string flag = IsFlagged(cell.Flag) ? $". {FlagLabel(cell.Flag)}" : string.Empty;
        string weeks = cell.Samples == 1 ? "1 week" : $"{cell.Samples} weeks";
        string parties = cell.PartySamples == 0 ? string.Empty
            : $". A party on {cell.PartySamples} of {cell.Samples} weeks, {Format(cell.AveragePartyGames)} party games and {Format(cell.AverageExpectedChildren)} children on average";

        return $"{CellName(cell)}: {Format(cell.AverageGames)} games, {Format(cell.AveragePlayers)} players, {staff}{rate} (average of {weeks}){parties}{flag}";
    }
}
