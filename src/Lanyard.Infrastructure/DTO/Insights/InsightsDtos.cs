namespace Lanyard.Infrastructure.DTO.Insights;

// How a weekday-hour compares with the location's own typical games per staff-hour.
public enum StaffingFlag
{
    None = 0,

    // Too few weeks of that hour in the range (or too little data overall) to judge it.
    InsufficientData = 1,

    // Busier per person on shift than usual.
    Understaffed = 2,

    // Quieter per person on shift than usual, with more than one person on to spare.
    Overstaffed = 3,

    // At least half of this hour's occurrences had a party on. Party hours are left out of the
    // typical rate and aren't judged busy or quiet: the party brings its own staff and games.
    PartyHours = 4,

    // Games were played with nobody, or hardly anybody, clocked in. Kept apart from Understaffed: it
    // may be a missed clock-in, and the figures can't tell which.
    NoClockIns = 5
}

// Which way the headline count went against the period before. TooFew: the numbers are shown but are
// too small to say more or fewer. NoHistory: recording started after the period before did.
public enum InsightsVerdict
{
    NoHistory = 0,
    TooFew = 1,
    Same = 2,
    More = 3,
    Fewer = 4
}

// What the headline counts: laser games, or parties at a venue with no laser games.
public enum InsightsMeasure
{
    Games = 0,
    Parties = 1
}

// Admin may name any location of their company; a Manager is always pinned to their own.
public record InsightsQuery(int? LocationId, DateOnly From, DateOnly To)
{
    public const int MaxRangeDays = 93;
    public const int DefaultRangeDays = 28;

    public int Days => To.DayNumber - From.DayNumber + 1;
}

// One venue-local hour (Hour 14 is 14:00-15:00 UK time). Hours are not money: no pay is reported.
// Games counts every game; PartyGames is the part of it put down to a party (see
// InsightsRules.ClaimPartyGames). Parties is how many booked parties were on at some point in the hour
// and ExpectedChildren the children booked for them - counts only, never who. BookedPeople is everyone
// booked online into the sessions on in the hour, adults included; walk-ins aren't known.
// Null before the location's first session: nobody knows how many there were.
public record InsightsSlot(
    DateOnly Date,
    int Hour,
    bool IsOpen,
    string? Daypart,
    int Games,
    int Players,
    decimal ClockedHours,
    decimal RotaHours,
    int PartyGames = 0,
    int Parties = 0,
    int ExpectedChildren = 0,
    int? BookedPeople = null)
{
    public bool HasParty => Parties > 0;
    public int WalkInGames => Games - PartyGames;
    public bool HasActivity => Games > 0 || ClockedHours > 0 || RotaHours > 0 || Parties > 0 || BookedPeople > 0;
}

// One weekday-hour across the whole range, e.g. "Saturdays 14:00". Samples is how many open
// occurrences of that hour the range holds, so the averages are per occurrence.
// Below half a person on average there's too little clocked time to divide by: a few minutes
// either side of the hour would turn two games into "40 games per staff hour".
public static class InsightsLimits
{
    public const decimal MinAverageStaffForRate = 0.5m;
}

// Samples to RotaHours cover every open occurrence and are what the page shows. The Rate* figures
// cover only the occurrences with no party on, and are what the games-per-staff-hour rate, the
// typical rate and the busy/quiet flags use: a party's games and its party staff would otherwise
// decide what a normal Saturday afternoon looks like. With no parties they equal the totals.
// BookedSamples is the occurrences since sessions were first brought in, so the weeks before don't pull
// their average down.
public record InsightsCell(
    DayOfWeek Day,
    int Hour,
    int Samples,
    int Games,
    int Players,
    decimal ClockedHours,
    decimal RotaHours,
    StaffingFlag Flag,
    int PartyGames,
    int PartySamples,
    int ExpectedChildren,
    int RateSamples,
    int RateGames,
    decimal RateClockedHours,
    decimal RateRotaHours,
    int BookedPeople = 0,
    int BookedSamples = 0)
{
    public decimal AverageGames => Samples == 0 ? 0 : (decimal)Games / Samples;
    public decimal AveragePlayers => Samples == 0 ? 0 : (decimal)Players / Samples;
    public decimal AveragePartyGames => Samples == 0 ? 0 : (decimal)PartyGames / Samples;
    public decimal AverageExpectedChildren => Samples == 0 ? 0 : (decimal)ExpectedChildren / Samples;
    public decimal AverageBookedPeople => BookedSamples == 0 ? 0 : (decimal)BookedPeople / BookedSamples;

    // Clocked hours in a one-hour slot are the number of people on, on average.
    public decimal AverageStaff => Samples == 0 ? 0 : ClockedHours / Samples;
    public decimal AverageRotaStaff => Samples == 0 ? 0 : RotaHours / Samples;

    // The same, over the party-free occurrences only.
    public decimal RateAverageStaff => RateSamples == 0 ? 0 : RateClockedHours / RateSamples;
    public decimal RateAverageRotaStaff => RateSamples == 0 ? 0 : RateRotaHours / RateSamples;

    public decimal? GamesPerStaffHour => RateAverageStaff >= InsightsLimits.MinAverageStaffForRate ? RateGames / RateClockedHours : null;
}

// Parties and ExpectedChildren count the parties that start on this (UK) day, and Sessions and
// BookedPeople the sessions that do.
public record InsightsDay(
    DateOnly Date,
    int Games,
    int Players,
    decimal ClockedHours,
    decimal RotaHours,
    int OpenHours,
    int PartyGames = 0,
    int Parties = 0,
    int ExpectedChildren = 0,
    int Sessions = 0,
    int? BookedPeople = null)
{
    public int WalkInGames => Games - PartyGames;
}

public record InsightsDaypartRow(string Name, int Games, int Players, decimal ClockedHours, decimal RotaHours)
{
    public decimal? GamesPerStaffHour => ClockedHours > 0 ? Games / ClockedHours : null;
}

// Parties counts the booked parties starting in the range. PartiesWithoutLaserTime is how many of
// those kids' parties had no laser tag time and no location default to fall back on, so none of
// their games could be told apart from walk-ins.
public record InsightsTotals(
    int Games,
    int Players,
    decimal ClockedHours,
    decimal RotaHours,
    decimal ClockedHoursWhileOpen,
    int PartyGames = 0,
    int Parties = 0,
    int ExpectedChildren = 0,
    int PartiesWithoutLaserTime = 0,
    int Sessions = 0,
    int BookedPeople = 0)
{
    public int WalkInGames => Games - PartyGames;

    // All clocked time, including setting up and closing down, per game played.
    public decimal? LabourHoursPerGame => Games > 0 ? ClockedHours / Games : null;
    public decimal? GamesPerStaffHour => ClockedHours > 0 ? Games / ClockedHours : null;
    public decimal RotaMinusClockedHours => RotaHours - ClockedHours;
}

// Everything worked out from the raw facts, with no I/O (see InsightsRules).
public record InsightsFigures(
    InsightsTotals Totals,
    List<InsightsSlot> Slots,
    List<InsightsCell> Cells,
    List<InsightsDay> Days,
    List<InsightsDaypartRow> Dayparts,
    decimal? MedianGamesPerStaffHour,
    bool FlagsAvailable,
    string? FlagsUnavailableReason)
{
    // Worst first: understaffed by how far over the median, then overstaffed by how far under, then
    // the hours with no clock-ins, most games first.
    public IEnumerable<InsightsCell> FlaggedCells() => Cells
        .Where(x => x.Flag is StaffingFlag.Understaffed or StaffingFlag.Overstaffed or StaffingFlag.NoClockIns)
        .OrderBy(x => x.Flag switch { StaffingFlag.Understaffed => 0, StaffingFlag.Overstaffed => 1, _ => 2 })
        .ThenByDescending(x => x.Flag switch
        {
            StaffingFlag.Understaffed => x.GamesPerStaffHour ?? 0,
            StaffingFlag.Overstaffed => -(x.GamesPerStaffHour ?? 0),
            _ => x.AverageGames
        })
        .ThenBy(x => ((int)x.Day + 6) % 7)
        .ThenBy(x => x.Hour);

    // For a short list: the first few, with the last place kept for the busiest hour with no clock-ins
    // when there is one, so a long run of busy and quiet hours can't hide them.
    public List<InsightsCell> FlaggedCells(int most)
    {
        List<InsightsCell> all = [.. FlaggedCells()];
        List<InsightsCell> shown = [.. all.Take(most)];

        if (shown.Count > 0 && shown.All(x => x.Flag != StaffingFlag.NoClockIns)
            && all.FirstOrDefault(x => x.Flag == StaffingFlag.NoClockIns) is InsightsCell unclocked)
        {
            shown[^1] = unclocked;
        }

        return shown;
    }
}

// Neighbouring hours of one weekday with the same flag, e.g. "Saturday 14:00 to 17:00". ToHour is
// exclusive and 24 at midnight. Every figure is an average per hour over the hours with no party on.
// UsualStaff is how many people would have been on for those games at the location's typical rate.
public record InsightsBlock(
    DayOfWeek Day,
    int FromHour,
    int ToHour,
    StaffingFlag Flag,
    decimal AverageGames,
    decimal AverageStaff,
    decimal AverageRotaStaff,
    decimal UsualStaff)
{
    public int Hours => ToHour - FromHour;

    // From the rounded figures, so what's shown always adds up.
    public decimal Gap => Math.Abs(Math.Round(UsualStaff, 1) - Math.Round(AverageStaff, 1));
}

// One week (or the part of one at the end) of the period and the same days of the period before.
public record InsightsComparisonWeek(DateOnly From, DateOnly To, int Now, int Before);

// The period against the one before it, which is the same number of days a whole number of weeks
// earlier. Now and Before leave out any day the venue was shut, or open with no games recorded,
// or not over yet, together with the day it would have been set against, so both sides hold the same
// weekdays. The lists name those days, without their partners. A week with every day left out isn't in
// Weeks, so no Weeks at all means there was nothing to compare.
public record InsightsComparison(
    InsightsMeasure Measure,
    InsightsVerdict Verdict,
    DateOnly PreviousFrom,
    DateOnly PreviousTo,
    int Now,
    int Before,
    List<InsightsComparisonWeek> Weeks,
    List<DateOnly> ClosedDays,
    List<DateOnly> UnrecordedDays,
    // The first day anything was recorded, when that's too late to compare; otherwise null.
    DateOnly? RecordedSince = null,
    // Today, when the period runs up to it: part of a day can't be set against a whole one.
    DateOnly? UnfinishedDay = null)
{
    public int Difference => Now - Before;
    public int? PercentChange => Before == 0 ? null : (int)Math.Round(Math.Abs(Difference) * 100m / Before, MidpointRounding.AwayFromZero);

    // The first day a period of this length ending the day before could be compared.
    public DateOnly? AvailableFrom
    {
        get
        {
            int days = PreviousTo.DayNumber - PreviousFrom.DayNumber + 1;
            return RecordedSince?.AddDays((days + 6) / 7 * 7 + days);
        }
    }
}

// What the Insights page opens with: the period, the one before it, and how they compare. Bookings is null when
// the company doesn't use Parties. It holds takings, so it's kept off InsightsSummary, which a dashboard shows.
public record InsightsReport(InsightsSummary Summary, InsightsFigures Previous, InsightsComparison Comparison, InsightsBookings? Bookings = null)
{
    // Sessions brought in only since part-way through the period before would make it look empty. A week's
    // grace on a longer period, because a venue may only run them at weekends.
    public bool HasSessionsBefore => Summary.SessionsSince <= Comparison.PreviousFrom.AddDays(Summary.To.DayNumber - Summary.From.DayNumber >= 13 ? 6 : 0);
}

public record InsightsSummary(
    int LocationId,
    string LocationName,
    DateOnly From,
    DateOnly To,
    int KioskCount,
    int UnassignedKioskCount,
    bool HasOpeningHours,
    bool HasDayparts,
    InsightsFigures Figures,
    // False when the company doesn't use Parties: every party figure is then zero and the page and
    // export leave the party parts out.
    bool HasPartyData = false,
    // The day of the first session people booked tickets for. Null when none have ever been brought in,
    // or the company doesn't use Parties.
    DateOnly? SessionsSince = null)
{
    // False leaves the session parts out, as HasPartyData does for parties.
    public bool HasSessionData => SessionsSince <= To;
}
