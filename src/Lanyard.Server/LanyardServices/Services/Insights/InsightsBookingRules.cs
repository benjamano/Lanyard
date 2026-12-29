using Lanyard.Infrastructure.DTO.Insights;
using Lanyard.Infrastructure.Enum;

namespace Lanyard.Application.Services.Insights;

// When a party was booked, null when that isn't known, and when it is.
public readonly record struct PartyMadeFact(DateTime? BookedAtUtc, DateTime StartUtc);

// What a session took online, how many are booked into it and how many it holds. Null where it isn't known.
public readonly record struct SessionSalesFact(DateTime StartUtc, decimal? Takings, int People, int? Places);

// The first day each thing is known for at the location. Bookings made before the first party Lanyard has are
// missing the ones for parties that had already been, so they can't be counted from any earlier.
public readonly record struct BookingsKnownFrom(DateOnly? Parties, DateOnly? Takings, DateOnly? Places);

// The sums behind the booking cards on Insights, kept free of I/O like InsightsRules.
public static class InsightsBookingRules
{
    // Nothing is compared once more than one in this many isn't known.
    private const int MostUnknown = 20;

    // Upper ends in days, not included. A month is taken as 30.5 days.
    private static readonly (string Label, int Below)[] LeadBands =
    [
        ("Under 2 weeks", 14), ("2 to 4 weeks", 28), ("1 to 2 months", 61), ("2 to 3 months", 92), ("Over 3 months", int.MaxValue)
    ];

    public static InsightsBookings Calculate(DateOnly from, DateOnly to, IReadOnlyList<PartyMadeFact> parties, IReadOnlyList<SessionSalesFact> sessions, BookingsKnownFrom known, DateTime now)
    {
        bool isUnfinished = to >= RotaTime.Today(now);
        List<(DateOnly Day, int Ahead)> made = [.. parties
            .Where(x => x.BookedAtUtc is not null)
            .Select(x => (Day: RotaTime.LocalDate(x.BookedAtUtc!.Value), Party: RotaTime.LocalDate(x.StartUtc)))
            .Select(x => (x.Day, Math.Max(0, x.Party.DayNumber - x.Day.DayNumber)))];

        // One without a date could have been booked on any day up to the party.
        InsightsWeekly? partiesMade = Weekly(from, to, known.Parties, made.Select(x => (x.Day, 1m)), [.. parties.Select(x => RotaTime.LocalDate(x.StartUtc).DayOfWeek)],
            start => parties.Count(x => x.BookedAtUtc is null && RotaTime.LocalDate(x.StartUtc) >= start), isUnfinished);

        // Of the same bookings the first card counts, so the two add up to each other.
        List<int> ahead = partiesMade is null ? [] : [.. made.Where(x => x.Day >= (partiesMade.Since ?? from) && x.Day <= to).Select(x => x.Ahead)];

        return new InsightsBookings(
            partiesMade,
            LeadTimes(ahead),
            Weekly(from, to, known.Takings, sessions.Where(x => x.Takings is not null).Select(x => (RotaTime.LocalDate(x.StartUtc), x.Takings!.Value)), Weekdays(sessions),
                start => sessions.Count(x => x is { Takings: null, People: > 0 } && RotaTime.LocalDate(x.StartUtc) >= start && RotaTime.LocalDate(x.StartUtc) <= to), isUnfinished),
            Fullness(from, to, known.Places, sessions, now));
    }

    private static HashSet<DayOfWeek> Weekdays(IReadOnlyList<SessionSalesFact> sessions) => [.. sessions.Select(x => RotaTime.LocalDate(x.StartUtc).DayOfWeek)];

    // weekdays are the ones the venue has parties or sessions on. unknownFrom counts what couldn't be read from a day on.
    private static InsightsWeekly? Weekly(DateOnly from, DateOnly to, DateOnly? knownFrom, IEnumerable<(DateOnly Day, decimal Value)> values,
        HashSet<DayOfWeek> weekdays, Func<DateOnly, int> unknownFrom, bool isUnfinished)
    {
        if (knownFrom is not DateOnly known || known > to)
        {
            return null;
        }

        List<(DateOnly Day, decimal Value)> all = [.. values];
        DateOnly? since = Since(from, known, weekdays);
        DateOnly start = since ?? from;
        DateOnly previousFrom = InsightsHeadlines.PreviousFrom(from, to);

        decimal Sum(DateOnly first, DateOnly last) => all.Where(x => x.Day >= first && x.Day <= last).Sum(x => x.Value);

        List<InsightsWeekValue> weeks = [];

        for (DateOnly week = from; week <= to; week = week.AddDays(7))
        {
            DateOnly end = week.AddDays(6) < to ? week.AddDays(6) : to;

            if (end >= start)
            {
                DateOnly first = week > start ? week : start;
                weeks.Add(new InsightsWeekValue(first, end, Sum(first, end)));
            }
        }

        decimal total = Sum(start, to);
        int unknown = unknownFrom(start);

        // Part of a day can't be set against a whole one, and enough missing would look like a change of its own.
        bool canCompare = !isUnfinished && Since(previousFrom, known, weekdays) is null && unknownFrom(previousFrom) * MostUnknown <= all.Count;
        decimal? before = canCompare ? Sum(previousFrom, previousFrom.AddDays(to.DayNumber - from.DayNumber)) : null;

        return total == 0 && unknown == 0 && before is null or 0 ? null : new InsightsWeekly(total, before, since, weeks, unknown);
    }

    // Null when it's known for the whole period. That includes one that starts a few days before, when those are
    // weekdays the venue has nothing on, such as Monday to Friday where sessions are only at weekends.
    private static DateOnly? Since(DateOnly from, DateOnly known, HashSet<DayOfWeek> weekdays) =>
        known <= from || (known.DayNumber - from.DayNumber < 7
            && !Enumerable.Range(0, known.DayNumber - from.DayNumber).Any(x => weekdays.Contains(from.AddDays(x).DayOfWeek))) ? null : known;

    private static InsightsLeadTimes? LeadTimes(List<int> daysAhead)
    {
        if (daysAhead.Count == 0)
        {
            return null;
        }

        int below = 0;
        List<InsightsLeadBand> bands = [];

        foreach ((string label, int end) in LeadBands)
        {
            int start = below;
            bands.Add(new InsightsLeadBand(label, daysAhead.Count(x => x >= start && x < end)));
            below = end;
        }

        return new InsightsLeadTimes((int)Math.Round(InsightsRules.Median(daysAhead.Select(x => (decimal)x))!.Value, MidpointRounding.AwayFromZero), bands);
    }

    // Only sessions that have started, as the rest can still fill up. Every session counts the same, however big it is.
    private static InsightsFullness? Fullness(DateOnly from, DateOnly to, DateOnly? knownFrom, IReadOnlyList<SessionSalesFact> sessions, DateTime now)
    {
        List<InsightsFullTime> times = [.. sessions
            .Where(x => x.Places > 0 && x.StartUtc <= now)
            .Select(x => (Start: RotaTime.ToVenueLocal(x.StartUtc), Percent: x.People * 100m / x.Places!.Value))
            .Where(x => DateOnly.FromDateTime(x.Start) >= from && DateOnly.FromDateTime(x.Start) <= to)
            .GroupBy(x => (x.Start.DayOfWeek, Time: TimeOnly.FromDateTime(x.Start)))
            .Select(g => new InsightsFullTime(g.Key.DayOfWeek, g.Key.Time, g.Count(), g.Average(x => x.Percent)))
            .OrderByDescending(x => x.Percent)
            .ThenBy(x => ((int)x.Day + 6) % 7)
            .ThenBy(x => x.Start)];

        return times.Count == 0 || knownFrom is not DateOnly known ? null : new InsightsFullness(Since(from, known, Weekdays(sessions)), times);
    }
}
