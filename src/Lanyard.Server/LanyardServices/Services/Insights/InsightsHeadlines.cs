using Lanyard.Infrastructure.DTO.Insights;

namespace Lanyard.Application.Services.Insights;

// What the Insights page says first, worked out from the figures InsightsRules produces: whether
// there were more or fewer games than before, and which hours to look at. Every statement comes from
// a rule here, and none of them gives a reason: the figures don't hold one.
public static class InsightsHeadlines
{
    // Below this in either period the numbers are shown without saying more or fewer.
    public const int MinCompared = 30;

    // "More" or "fewer" needs a change of at least a tenth...
    public const decimal MinChange = 0.1m;

    // ...that is also bigger than counts this size wander by on their own. The spread of the
    // difference between two counts is about the square root of their sum; this many of those is
    // roughly a one in twenty chance of saying it wrongly.
    public const int ChanceSpreads = 2;

    // The same number of days, a whole number of weeks earlier, so a Saturday is always set against
    // a Saturday. For whole weeks that's the period immediately before.
    public static DateOnly PreviousFrom(DateOnly from, DateOnly to)
    {
        int days = to.DayNumber - from.DayNumber + 1;
        return from.AddDays(-((days + 6) / 7 * 7));
    }

    // today is left out when the period runs up to it, because it isn't over.
    // closedDays are the days marked Closed on the rota in either period. firstGame and firstParty are
    // the first days the location ever recorded one; null if it never has. Without opening hours a day
    // only counts as open once something happened on it, so OpenHours can't show that a day was missed.
    public static InsightsComparison Compare(DateOnly from, DateOnly to, InsightsFigures now, InsightsFigures before,
        IReadOnlySet<DateOnly> closedDays, DateOnly? firstGame, DateOnly? firstParty, DateOnly? today = null, bool hasOpeningHours = true)
    {
        DateOnly previousFrom = PreviousFrom(from, to);
        DateOnly previousTo = previousFrom.AddDays(to.DayNumber - from.DayNumber);

        // A venue with no laser games is judged on its parties instead.
        bool anyGames = now.Totals.Games > 0 || before.Totals.Games > 0;
        bool anyParties = now.Totals.Parties > 0 || before.Totals.Parties > 0;
        InsightsMeasure measure = !anyGames && anyParties ? InsightsMeasure.Parties : InsightsMeasure.Games;
        int Count(InsightsDay day) => measure == InsightsMeasure.Games ? day.Games : day.Parties;

        // Recording has to cover the whole period before, or a new kiosk would look like a rush.
        DateOnly? first = measure == InsightsMeasure.Games ? firstGame : firstParty;
        bool MayHaveBeenOpen(InsightsDay day) => (day.OpenHours > 0 || !hasOpeningHours) && !closedDays.Contains(day.Date);
        DateOnly firstOpen = before.Days.FirstOrDefault(MayHaveBeenOpen)?.Date ?? previousFrom;

        if (first is null || first > firstOpen)
        {
            return new InsightsComparison(measure, InsightsVerdict.NoHistory, previousFrom, previousTo,
                now.Days.Sum(Count), before.Days.Sum(Count), [], [], [], first);
        }

        DateOnly? unfinished = today is DateOnly date && date >= from && date <= to ? date : null;
        List<InsightsComparisonWeek> weeks = [];
        List<DateOnly> closed = [];
        List<DateOnly> unrecorded = [];

        for (int start = 0; start < now.Days.Count; start += 7)
        {
            List<(InsightsDay Now, InsightsDay Before)> pairs = [.. now.Days.Zip(before.Days).Skip(start).Take(7)];
            int nowTotal = 0, beforeTotal = 0;
            bool anyCompared = false;

            foreach ((InsightsDay a, InsightsDay b) in pairs)
            {
                if (a.Date == unfinished)
                {
                    continue;
                }

                closed.AddRange(new[] { a.Date, b.Date }.Where(closedDays.Contains));

                // Open all day without one game, against a day that had some, may be a kiosk that was
                // off, and the figures can't tell. A day with no parties is nothing unusual.
                if (measure == InsightsMeasure.Games && (a.Games == 0) != (b.Games == 0))
                {
                    unrecorded.AddRange(new[] { a, b }
                        .Where(x => x.Games == 0 && MayHaveBeenOpen(x))
                        .Select(x => x.Date));
                }

                if (new[] { a.Date, b.Date }.Any(x => closed.Contains(x) || unrecorded.Contains(x)))
                {
                    continue;
                }

                anyCompared = true;
                nowTotal += Count(a);
                beforeTotal += Count(b);
            }

            if (anyCompared)
            {
                weeks.Add(new InsightsComparisonWeek(pairs[0].Now.Date, pairs[^1].Now.Date, nowTotal, beforeTotal));
            }
        }

        int nowCount = weeks.Sum(x => x.Now);
        int beforeCount = weeks.Sum(x => x.Before);

        return new InsightsComparison(measure, Verdict(nowCount, beforeCount), previousFrom, previousTo, nowCount, beforeCount, weeks,
            [.. closed.Order()], [.. unrecorded.Order()], null, unfinished);
    }

    public static InsightsVerdict Verdict(int now, int before)
    {
        if (now < MinCompared || before < MinCompared)
        {
            return InsightsVerdict.TooFew;
        }

        long difference = now - before;
        bool bigEnough = Math.Abs(difference) >= before * MinChange;
        bool beyondChance = difference * difference >= (long)ChanceSpreads * ChanceSpreads * (now + before);

        return !bigEnough || !beyondChance ? InsightsVerdict.Same : difference > 0 ? InsightsVerdict.More : InsightsVerdict.Fewer;
    }

    // The flagged hours, neighbouring ones joined, with the most staff hours out of line first.
    public static List<InsightsBlock> Blocks(InsightsFigures figures)
    {
        List<List<InsightsCell>> runs = [];

        foreach (InsightsCell cell in figures.FlaggedCells().OrderBy(x => ((int)x.Day + 6) % 7).ThenBy(x => x.Hour))
        {
            InsightsCell? last = runs.LastOrDefault()?[^1];

            if (last is not null && last.Day == cell.Day && last.Flag == cell.Flag && last.Hour + 1 == cell.Hour)
            {
                runs[^1].Add(cell);
            }
            else
            {
                runs.Add([cell]);
            }
        }

        return [.. runs
            .Select(run => new InsightsBlock(
                run[0].Day,
                run[0].Hour,
                run[^1].Hour + 1,
                run[0].Flag,
                run.Average(RateAverageGames),
                run.Average(x => x.RateAverageStaff),
                run.Average(x => x.RateAverageRotaStaff),
                UsualStaff(run, figures.MedianGamesPerStaffHour)))
            .OrderByDescending(x => x.Gap * x.Hours)
            .ThenBy(x => ((int)x.Day + 6) % 7)
            .ThenBy(x => x.FromHour)];
    }

    private static decimal RateAverageGames(InsightsCell cell) => cell.RateSamples == 0 ? 0 : (decimal)cell.RateGames / cell.RateSamples;

    // How many people those games would usually have had on. Never fewer than one where there were too
    // many: an open venue can't be left empty.
    private static decimal UsualStaff(List<InsightsCell> run, decimal? typicalRate)
    {
        if (typicalRate is not decimal typical || typical <= 0)
        {
            return 0;
        }

        decimal usual = run.Average(RateAverageGames) / typical;
        return run[0].Flag == StaffingFlag.Overstaffed ? Math.Max(1, usual) : usual;
    }
}
