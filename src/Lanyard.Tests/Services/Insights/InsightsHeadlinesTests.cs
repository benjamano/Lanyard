using Lanyard.Application.Services.Insights;
using Lanyard.Infrastructure.DTO.Insights;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Insights;

// What the Insights page says first: more or fewer than before, and which hours to look at.
[TestClass]
public class InsightsHeadlinesTests
{
    // A Monday; four weeks from here ends on Sunday 1 November, so the clocks change inside it.
    private static readonly DateOnly From = new(2026, 10, 5);
    private static readonly DateOnly To = From.AddDays(27);
    private static readonly DateOnly LongAgo = new(2025, 1, 1);
    private static readonly HashSet<DateOnly> NeverClosed = [];

    private static readonly List<LocationOpeningHours> Hours = [.. Enum.GetValues<DayOfWeek>().Select(d => new LocationOpeningHours
    {
        LocationId = 1, DayOfWeek = d, OpensAt = new TimeOnly(10, 0), ClosesAt = new TimeOnly(18, 0), IsActive = true
    })];

    // The given number of games or parties on each day, all in the middle of the day.
    private static InsightsFigures Figures(DateOnly from, DateOnly to, Func<DateOnly, int> games, HashSet<DateOnly>? closed = null, Func<DateOnly, int>? parties = null, bool openingHours = true)
    {
        List<GameFact> facts = [];
        List<PartyFact> booked = [];

        for (DateOnly day = from; day <= to; day = day.AddDays(1))
        {
            DateTime noon = RotaTime.ToUtc(day, new TimeOnly(12, 0));
            facts.AddRange(Enumerable.Range(0, games(day)).Select(i => new GameFact(noon.AddMinutes(10 + i), 600, 6)));
            booked.AddRange(Enumerable.Range(0, parties?.Invoke(day) ?? 0).Select(_ => new PartyFact(noon, noon.AddHours(2), null, null, 10)));
        }

        return InsightsRules.Calculate(from, to, facts, [], [], new OpeningCalendar(openingHours ? Hours : [], InsightsRulesTests.Closures(closed)), [], booked, null);
    }

    private static InsightsComparison Compare(Func<DateOnly, int> now, Func<DateOnly, int> before, DateOnly? from = null, DateOnly? to = null,
        HashSet<DateOnly>? closed = null, DateOnly? firstGame = null, Func<DateOnly, int>? parties = null, DateOnly? firstParty = null, DateOnly? today = null,
        bool openingHours = true)
    {
        DateOnly start = from ?? From, end = to ?? To;
        DateOnly previous = InsightsHeadlines.PreviousFrom(start, end);
        DateOnly previousEnd = previous.AddDays(end.DayNumber - start.DayNumber);

        return InsightsHeadlines.Compare(start, end, Figures(start, end, now, closed, parties, openingHours),
            Figures(previous, previousEnd, before, closed, parties, openingHours),
            closed ?? NeverClosed, firstGame ?? LongAgo, firstParty, today, openingHours);
    }

    // ---- The period before ----

    [TestMethod]
    [DataRow(28, 28)]
    [DataRow(7, 7)]
    [DataRow(10, 14)]
    [DataRow(1, 7)]
    public void PreviousFrom_GoesBackWholeWeeks_SoWeekdaysLineUp(int days, int expectedShift)
    {
        DateOnly previous = InsightsHeadlines.PreviousFrom(From, From.AddDays(days - 1));

        Assert.AreEqual(From.AddDays(-expectedShift), previous);
        Assert.AreEqual(From.DayOfWeek, previous.DayOfWeek);
    }

    // ---- More, fewer or the same ----

    [TestMethod]
    public void Compare_SaysMore_WhenTheChangeIsBigAndUnlikelyToBeChance()
    {
        InsightsComparison result = Compare(_ => 30, _ => 25);

        Assert.AreEqual(InsightsVerdict.More, result.Verdict);
        Assert.AreEqual(840, result.Now);
        Assert.AreEqual(700, result.Before);
        Assert.AreEqual(20, result.PercentChange);
        Assert.AreEqual(From.AddDays(-28), result.PreviousFrom);
        Assert.AreEqual(From.AddDays(-1), result.PreviousTo);
    }

    [TestMethod]
    public void Compare_SaysFewer()
    {
        Assert.AreEqual(InsightsVerdict.Fewer, Compare(_ => 25, _ => 30).Verdict);
    }

    [TestMethod]
    public void Compare_SaysTheSame_UnderTenPercent()
    {
        // 2,940 against 2,800 is further apart than chance would explain, but only 5%.
        Assert.AreEqual(InsightsVerdict.Same, Compare(_ => 105, _ => 100).Verdict);
    }

    [TestMethod]
    public void Compare_SaysTheSame_WhenASmallCountCouldBeChance()
    {
        // 56 against 42 is a third more, but counts that small wander by that much on their own:
        // 14 more, where twice the square root of 98 is just under 20.
        InsightsComparison result = Compare(_ => 2, d => d.DayNumber % 2 == 0 ? 2 : 1);

        Assert.AreEqual(33, result.PercentChange);
        Assert.AreEqual(InsightsVerdict.Same, result.Verdict);
    }

    [TestMethod]
    public void Compare_GivesNoVerdict_UnderThirtyInEitherPeriod()
    {
        Assert.AreEqual(InsightsVerdict.TooFew, Compare(_ => 5, _ => 1).Verdict);
        Assert.AreEqual(InsightsVerdict.TooFew, Compare(_ => 1, _ => 5).Verdict);
    }

    // ---- Days left out ----

    [TestMethod]
    public void Compare_LeavesOutAClosedDay_AndTheDayItWouldBeSetAgainst()
    {
        DateOnly closed = From.AddDays(8);
        InsightsComparison result = Compare(d => d == closed ? 0 : 20, _ => 20, closed: [closed]);

        Assert.AreEqual(27 * 20, result.Now);
        Assert.AreEqual(27 * 20, result.Before);
        Assert.AreEqual(InsightsVerdict.Same, result.Verdict);
        CollectionAssert.AreEqual(new[] { closed }, result.ClosedDays);
        Assert.AreEqual(0, result.UnrecordedDays.Count);
        Assert.AreEqual(120, result.Weeks[1].Now);
        Assert.AreEqual(120, result.Weeks[1].Before);
    }

    [TestMethod]
    public void Compare_LeavesOutADayClosedInThePeriodBefore()
    {
        DateOnly closed = From.AddDays(-20);
        InsightsComparison result = Compare(_ => 20, d => d == closed ? 0 : 20, closed: [closed]);

        Assert.AreEqual(27 * 20, result.Now);
        Assert.AreEqual(27 * 20, result.Before);
        CollectionAssert.AreEqual(new[] { closed }, result.ClosedDays);
    }

    [TestMethod]
    public void Compare_LeavesOutOpenDaysWithNoGames_ThatMayBeAKioskThatWasOff()
    {
        DateOnly[] off = [From.AddDays(1), From.AddDays(2), From.AddDays(3)];
        InsightsComparison result = Compare(d => off.Contains(d) ? 0 : 20, _ => 20);

        Assert.AreEqual(result.Before, result.Now);
        Assert.AreEqual(InsightsVerdict.Same, result.Verdict);
        CollectionAssert.AreEqual(off, result.UnrecordedDays);
        Assert.AreEqual(0, result.ClosedDays.Count);
    }

    [TestMethod]
    public void Compare_LeavesOutToday_BecauseItIsNotOver()
    {
        InsightsComparison result = Compare(d => d == To ? 3 : 20, _ => 20, today: To);

        Assert.AreEqual(27 * 20, result.Now);
        Assert.AreEqual(27 * 20, result.Before);
        Assert.AreEqual(To, result.UnfinishedDay);
        Assert.AreEqual(0, result.UnrecordedDays.Count);
    }

    [TestMethod]
    public void Compare_DoesNotCallTodayUnrecorded_BeforeItsFirstGame()
    {
        InsightsComparison result = Compare(d => d == To ? 0 : 20, _ => 20, today: To);

        Assert.AreEqual(To, result.UnfinishedDay);
        Assert.AreEqual(0, result.UnrecordedDays.Count);
    }

    [TestMethod]
    public void Compare_DoesNotListADayWithNoGamesOnEitherSide()
    {
        // Laser tag that only runs at weekends: Mondays to Fridays are 0 against 0.
        InsightsComparison result = Compare(d => d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? 20 : 0,
            d => d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? 20 : 0);

        Assert.AreEqual(160, result.Now);
        Assert.AreEqual(0, result.UnrecordedDays.Count);
    }

    [TestMethod]
    public void Compare_WithNoOpeningHours_LeavesOutDaysWithNoGames()
    {
        // Nothing says those five days were open or shut, so they can't be set against days with games.
        InsightsComparison result = Compare(d => d >= From.AddDays(7) && d < From.AddDays(12) ? 0 : 20, _ => 20, openingHours: false);

        Assert.AreEqual(23 * 20, result.Now);
        Assert.AreEqual(23 * 20, result.Before);
        Assert.AreEqual(InsightsVerdict.Same, result.Verdict);
        Assert.AreEqual(5, result.UnrecordedDays.Count);
    }

    [TestMethod]
    public void Compare_HasNoWeeks_WhenEveryDayIsLeftOut()
    {
        InsightsComparison result = Compare(_ => 40, _ => 40, from: To, to: To, today: To);

        Assert.AreEqual(InsightsVerdict.TooFew, result.Verdict);
        Assert.AreEqual(0, result.Weeks.Count);
    }

    [TestMethod]
    public void Compare_LeavesOutAWeekWithNothingToCompare()
    {
        InsightsComparison result = Compare(_ => 20, d => d < From.AddDays(-21) ? 0 : 20);

        Assert.AreEqual(3, result.Weeks.Count);
        Assert.AreEqual(From.AddDays(7), result.Weeks[0].From);
    }

    // ---- History ----

    [TestMethod]
    public void Compare_WithNoOpeningHours_StillNeedsRecordingToCoverThePeriodBefore()
    {
        DateOnly firstGame = From.AddDays(-10);
        InsightsComparison result = Compare(_ => 20, d => d >= firstGame ? 20 : 0, firstGame: firstGame, openingHours: false);

        Assert.AreEqual(InsightsVerdict.NoHistory, result.Verdict);
        Assert.AreEqual(firstGame, result.RecordedSince);
    }

    [TestMethod]
    public void Compare_NeedsRecordingToCoverThePeriodBefore()
    {
        DateOnly firstGame = From.AddDays(-10);
        InsightsComparison result = Compare(_ => 20, d => d >= firstGame ? 20 : 0, firstGame: firstGame);

        Assert.AreEqual(InsightsVerdict.NoHistory, result.Verdict);
        Assert.AreEqual(firstGame, result.RecordedSince);
        Assert.AreEqual(firstGame.AddDays(56), result.AvailableFrom);
        Assert.AreEqual(28 * 20, result.Now);
        Assert.AreEqual(0, result.Weeks.Count);
    }

    [TestMethod]
    public void Compare_AllowsAPeriodThatStartsOnAClosedDay()
    {
        DateOnly closed = From.AddDays(-28);
        InsightsComparison result = Compare(_ => 20, d => d == closed ? 0 : 20, closed: [closed], firstGame: closed.AddDays(1));

        Assert.AreEqual(InsightsVerdict.Same, result.Verdict);
        Assert.IsNull(result.RecordedSince);
    }

    // ---- Venues with no laser games, and nothing at all ----

    [TestMethod]
    public void Compare_CountsParties_WhenThereAreNoGames()
    {
        InsightsComparison result = Compare(_ => 0, _ => 0, parties: d => d >= From ? 3 : 2, firstParty: LongAgo);

        Assert.AreEqual(InsightsMeasure.Parties, result.Measure);
        Assert.AreEqual(84, result.Now);
        Assert.AreEqual(56, result.Before);
        Assert.AreEqual(InsightsVerdict.More, result.Verdict);
        Assert.AreEqual(0, result.UnrecordedDays.Count);
    }

    [TestMethod]
    public void Compare_HasNoHistory_WhenNothingWasEverRecorded()
    {
        DateOnly previous = InsightsHeadlines.PreviousFrom(From, To);
        InsightsComparison result = InsightsHeadlines.Compare(From, To, Figures(From, To, _ => 0), Figures(previous, From.AddDays(-1), _ => 0), NeverClosed, null, null);

        Assert.AreEqual(InsightsVerdict.NoHistory, result.Verdict);
        Assert.AreEqual(0, result.Now);
        Assert.IsNull(result.RecordedSince);
        Assert.IsNull(result.AvailableFrom);
    }

    [TestMethod]
    public void Compare_EndsWithAPartWeek()
    {
        InsightsComparison result = Compare(_ => 10, _ => 10, to: From.AddDays(9));

        Assert.AreEqual(2, result.Weeks.Count);
        Assert.AreEqual(70, result.Weeks[0].Now);
        Assert.AreEqual(30, result.Weeks[1].Now);
        Assert.AreEqual(From.AddDays(9), result.Weeks[1].To);
    }

    // ---- Hours to look at ----

    private static InsightsCell Cell(int hour, StaffingFlag flag, int games, decimal clocked, DayOfWeek day = DayOfWeek.Saturday, decimal rota = 0m) =>
        new(day, hour, 4, games, games * 6, clocked, rota, flag, 0, 0, 0, 4, games, clocked, rota);

    private static List<InsightsBlock> Blocks(params InsightsCell[] cells) =>
        InsightsHeadlines.Blocks(new InsightsFigures(new InsightsTotals(0, 0, 0, 0, 0), [], [.. cells], [], [], 2m, true, null));

    [TestMethod]
    public void Blocks_JoinNeighbouringHoursWithTheSameFlag()
    {
        // Two people on for eight games an hour; at two games per person it would usually be four.
        List<InsightsBlock> blocks = Blocks(
            Cell(14, StaffingFlag.Understaffed, 32, 8m), Cell(15, StaffingFlag.Understaffed, 32, 8m),
            Cell(16, StaffingFlag.None, 8, 8m), Cell(17, StaffingFlag.Understaffed, 24, 4m));

        Assert.AreEqual(2, blocks.Count);
        Assert.AreEqual((14, 16, 2), (blocks[0].FromHour, blocks[0].ToHour, blocks[0].Hours));
        Assert.AreEqual(8m, blocks[0].AverageGames);
        Assert.AreEqual(2m, blocks[0].AverageStaff);
        Assert.AreEqual(4m, blocks[0].UsualStaff);
        Assert.AreEqual(2m, blocks[0].Gap);
        Assert.AreEqual((17, 18), (blocks[1].FromHour, blocks[1].ToHour));
    }

    [TestMethod]
    public void Blocks_NeverJoinDifferentFlagsOrDays()
    {
        List<InsightsBlock> blocks = Blocks(
            Cell(14, StaffingFlag.Understaffed, 32, 8m), Cell(15, StaffingFlag.Overstaffed, 4, 12m),
            Cell(16, StaffingFlag.Overstaffed, 4, 12m, DayOfWeek.Sunday));

        Assert.AreEqual(3, blocks.Count);
    }

    [TestMethod]
    public void Blocks_NeverSuggestAnEmptyVenue()
    {
        // No games at all: the usual rate would say nobody, but someone has to be there.
        InsightsBlock block = Blocks(Cell(10, StaffingFlag.Overstaffed, 0, 12m)).Single();

        Assert.AreEqual(1m, block.UsualStaff);
        Assert.AreEqual(2m, block.Gap);
    }

    [TestMethod]
    public void Blocks_PutTheMostStaffHoursFirst_AndIgnoreUnflaggedHours()
    {
        List<InsightsBlock> blocks = Blocks(
            Cell(10, StaffingFlag.Understaffed, 32, 8m, DayOfWeek.Monday),
            Cell(14, StaffingFlag.Understaffed, 32, 8m), Cell(15, StaffingFlag.Understaffed, 32, 8m),
            Cell(12, StaffingFlag.PartyHours, 32, 8m), Cell(19, StaffingFlag.InsufficientData, 1, 1m));

        CollectionAssert.AreEqual(new[] { DayOfWeek.Saturday, DayOfWeek.Monday }, blocks.Select(x => x.Day).ToArray());
    }

    [TestMethod]
    public void Blocks_GiveWhatTheRotaHad_ForHoursWithNoClockIns()
    {
        InsightsBlock block = Blocks(Cell(20, StaffingFlag.NoClockIns, 8, 0m, DayOfWeek.Wednesday, rota: 8m)).Single();

        Assert.AreEqual(StaffingFlag.NoClockIns, block.Flag);
        Assert.AreEqual(2m, block.AverageGames);
        Assert.AreEqual(2m, block.AverageRotaStaff);
    }

    [TestMethod]
    public void Blocks_LeavePartyStaffOutOfWhatTheRotaHad()
    {
        // Six people on the rota for the one Saturday with a party, and nobody for the other three.
        InsightsCell cell = Cell(18, StaffingFlag.NoClockIns, 9, 0m) with { RotaHours = 6m, PartySamples = 1, RateSamples = 3, RateRotaHours = 0m };

        Assert.AreEqual(0m, Blocks(cell).Single().AverageRotaStaff);
    }

    [TestMethod]
    public void FlaggedCells_KeepAPlaceForHoursWithNoClockIns()
    {
        InsightsCell[] cells = [Cell(10, StaffingFlag.Understaffed, 32, 8m), Cell(12, StaffingFlag.Understaffed, 30, 8m),
            Cell(14, StaffingFlag.Understaffed, 28, 8m), Cell(20, StaffingFlag.NoClockIns, 8, 0m)];
        InsightsFigures figures = new(new InsightsTotals(0, 0, 0, 0, 0), [], [.. cells], [], [], 2m, true, null);

        CollectionAssert.AreEqual(new[] { 10, 12, 20 }, figures.FlaggedCells(3).Select(x => x.Hour).ToArray());
        CollectionAssert.AreEqual(new[] { 10, 12, 14, 20 }, figures.FlaggedCells(8).Select(x => x.Hour).ToArray());
    }
}
