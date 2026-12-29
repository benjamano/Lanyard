namespace Lanyard.Infrastructure.DTO.Insights;

// One week (or the part of one at the end) of the period.
public record InsightsWeekValue(DateOnly From, DateOnly To, decimal Value);

// Something added up by week. Before is the same days of the period before, null when it isn't all known.
// Since is the first day it's known for, when that's part-way through the period; the weeks before it are left out.
// Unknown is how many parties or sessions of the period aren't in it, because their date or takings couldn't be read.
public record InsightsWeekly(decimal Total, decimal? Before, DateOnly? Since, List<InsightsWeekValue> Weeks, int Unknown = 0);

public record InsightsLeadBand(string Label, int Parties);

// How far ahead the bookings made in the period were. Half of them were further ahead than MedianDays.
public record InsightsLeadTimes(int MedianDays, List<InsightsLeadBand> Bands);

// The sessions starting at one time on one weekday: how many there were, and the average share of their places
// that were booked online.
public record InsightsFullTime(DayOfWeek Day, TimeOnly Start, int Sessions, decimal Percent);

public record InsightsFullness(DateOnly? Since, List<InsightsFullTime> Times);

// What the booking system says about the period, as totals only. Each part is null when there's nothing to show.
public record InsightsBookings(InsightsWeekly? PartiesMade, InsightsLeadTimes? LeadTimes, InsightsWeekly? Takings, InsightsFullness? Fullness)
{
    public bool HasAny => PartiesMade is not null || LeadTimes is not null || Takings is not null || Fullness is not null;
}
