using Lanyard.Application.Services.Home;
using Lanyard.Infrastructure.DTO.Home;
using Lanyard.Infrastructure.DTO.OperationsAlerts;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Tests.Services.Home;

[TestClass]
public class HomeDayRulesTests
{
    // A Saturday in winter, so venue time is UTC.
    private static readonly DateOnly _day = new(2027, 1, 16);

    private static DateTime At(int hour, int minute = 0) => RotaTime.StartOfDayUtc(_day).AddHours(hour).AddMinutes(minute);

    private static HomeShift Shift(string user, DateTime start, DateTime end, string position = "Marshal", int order = 0, bool clockedIn = false) =>
        new(Guid.NewGuid(), user, user, "Tester", $"{user} Tester", position, order, start, end, clockedIn);

    private static LocationOpeningHours Hours(DayOfWeek day, int opens, int closes) =>
        new() { LocationId = 1, DayOfWeek = day, OpensAt = new TimeOnly(opens, 0), ClosesAt = new TimeOnly(closes, 0), IsActive = true };

    private static RotaHoliday Closed(DateOnly day) =>
        new() { CompanyId = 1, LocationId = 1, Name = "Refit", Kind = RotaHolidayKind.Closed, StartDate = day, EndDate = day };

    [TestMethod]
    public void OpeningOn_ClosedDay_SkipsClosuresToTheNextDayItOpens()
    {
        LocationOpeningHours[] hours = [Hours(DayOfWeek.Sunday, 10, 18), Hours(DayOfWeek.Tuesday, 12, 19)];

        HomeOpening opening = HomeDayRules.OpeningOn(_day, new(hours, [Closed(_day.AddDays(1))]));

        Assert.IsNull(opening.OpensUtc);
        Assert.AreEqual("Closed today. Opens on Tuesday at 12:00", HomeDayRules.DescribeOpening(opening, At(10)));
    }

    [TestMethod]
    public void OpeningOn_ClosingAfterMidnight_ClosesTheNextDay()
    {
        HomeOpening opening = HomeDayRules.OpeningOn(_day, new([Hours(DayOfWeek.Saturday, 18, 2)], []));

        Assert.AreEqual(At(26), opening.ClosesUtc);
    }

    [TestMethod]
    [DataRow(9, "Opens at 10:00")]
    [DataRow(12, "Open until 20:00")]
    [DataRow(21, "Closed at 20:00")]
    public void DescribeOpening_FollowsTheClock(int hour, string expected)
    {
        HomeOpening opening = HomeDayRules.OpeningOn(_day, new([Hours(DayOfWeek.Saturday, 10, 20)], []));

        Assert.AreEqual(expected, HomeDayRules.DescribeOpening(opening, At(hour)));
    }

    [TestMethod]
    public void DescribeOpening_WithNoHoursAtAll_SaysSo()
    {
        Assert.AreEqual("Opening hours not set", HomeDayRules.DescribeOpening(HomeDayRules.OpeningOn(_day, new([], [])), At(10)));
    }

    [TestMethod]
    public void Window_CoversOpeningHoursAndAnythingOutsideThem_InWholeHours()
    {
        HomeBoard board = new() { Date = _day, OpensUtc = At(10), ClosesUtc = At(20), Shifts = [Shift("Sam", At(9, 30), At(20, 15))] };

        HomeWindow window = HomeDayRules.Window(board);

        Assert.AreEqual(At(9), window.StartUtc);
        Assert.AreEqual(At(21), window.EndUtc);
        Assert.AreEqual(13, window.Hours.Count());
        Assert.AreEqual(50, window.Percent(At(15)));
    }

    [TestMethod]
    public void Rows_PutTwoShiftsOnePersonOnOneRow_AndFollowPositionOrder()
    {
        HomeBoard board = new()
        {
            Date = _day,
            Shifts = [Shift("Sam", At(16), At(20), order: 2), Shift("Sam", At(9), At(12), order: 2), Shift("Priya", At(12), At(20), "Duty manager", 1)],
            Gaps = [new HomeGap(Guid.NewGuid(), "Duty manager", 1, At(9), At(12), [])]
        };

        List<HomeRow> rows = HomeDayRules.Rows(board);

        CollectionAssert.AreEqual(new[] { "Nobody on", "Priya Tester", "Sam Tester" }, rows.Select(x => x.Name).ToArray());
        Assert.AreEqual(2, rows[2].Shifts.Count);
        Assert.AreEqual(At(9), rows[2].StartUtc);
    }

    [TestMethod]
    public void Headcounts_StepWhenSomeoneStartsOrFinishes_AndSkipEmptyStretches()
    {
        List<HomeHeadcount> counts = HomeDayRules.Headcounts(
        [
            Shift("Sam", At(9), At(13)), Shift("Callum", At(11), At(13)), Shift("Tom", At(15), At(17)), Shift("Grace", At(17), At(18))
        ]);

        CollectionAssert.AreEqual(new[]
        {
            new HomeHeadcount(At(9), At(11), 1), new HomeHeadcount(At(11), At(13), 2),
            // Tom hands over to Grace: still one person, so one unbroken block.
            new HomeHeadcount(At(15), At(18), 1)
        }, counts);
    }

    [TestMethod]
    public void Lanes_OnlyOverlappingItemsShareTheWidth()
    {
        (string Name, DateTime Start, DateTime End)[] parties =
            [("Noah", At(11), At(13)), ("Ava", At(13), At(15)), ("Isla", At(14), At(16)), ("Harry", At(16), At(18))];

        List<HomeLane<(string Name, DateTime Start, DateTime End)>> lanes = HomeDayRules.Lanes(parties, x => x.Start, x => x.End);

        CollectionAssert.AreEqual(new[] { "Noah 0/1", "Ava 0/2", "Isla 1/2", "Harry 0/1" },
            lanes.Select(x => $"{x.Item.Name} {x.Lane}/{x.LaneCount}").ToArray());
    }

    [TestMethod]
    public void ShortNames_AddOnlyAsMuchSurnameAsItTakes()
    {
        Dictionary<string, HomeShortName> names = HomeDayRules.ShortNames(
        [
            ("1", "Sam", "Wright", "Sam Wright"), ("2", "sam", "Patel", "sam Patel"), ("3", "Grace", "Bennett", "Grace Bennett"),
            ("4", "Tom", "Hughes", "Tom Hughes"), ("5", "Tom", "Harris", "Tom Harris"), ("6", "", "", "kiosk-user")
        ]);

        Assert.AreEqual("Sam W", names["1"].ToString());
        Assert.AreEqual("sam P", names["2"].ToString());
        Assert.AreEqual("Grace", names["3"].ToString());
        Assert.AreEqual("Tom Hu", names["4"].ToString());
        Assert.AreEqual("Tom Ha", names["5"].ToString());
        Assert.AreEqual("kiosk-user", names["6"].ToString());
    }

    [TestMethod]
    public void ShortNames_IdenticalNames_StopAtTheFullSurname()
    {
        Dictionary<string, HomeShortName> names = HomeDayRules.ShortNames([("1", "Amy", "Lee", "Amy Lee"), ("2", "Amy", "Lee", "Amy Lee")]);

        Assert.AreEqual("Amy Lee", names["1"].ToString());
        Assert.AreEqual("Amy Lee", names["2"].ToString());
    }

    [TestMethod]
    public void IsLate_OnlyAfterTheGracePeriod_AndOnlyWhereClockInsAreChecked()
    {
        HomeShift shift = Shift("Grace", At(13), At(20));
        HomeBoard board = new() { Date = _day, Shifts = [shift], LateAfterMinutes = 15 };

        Assert.IsFalse(HomeDayRules.IsLate(shift, board, At(13, 14)));
        Assert.IsTrue(HomeDayRules.IsLate(shift, board, At(13, 15)));
        Assert.IsFalse(HomeDayRules.IsLate(shift, board, At(20)));
        Assert.IsFalse(HomeDayRules.IsLate(shift with { HasClockedIn = true }, board, At(14)));
        Assert.IsFalse(HomeDayRules.IsLate(shift, board with { LateAfterMinutes = null }, At(14)));
    }

    [TestMethod]
    public void NeedsDoing_FromAnHourBeforeItIsDue()
    {
        HomeChecklist checklist = new("Closing checks", At(20), 3, 11);

        Assert.IsFalse(HomeDayRules.NeedsDoing(checklist, At(18, 59)));
        Assert.IsTrue(HomeDayRules.NeedsDoing(checklist, At(19)));
        Assert.IsFalse(HomeDayRules.NeedsDoing(checklist with { Done = 11 }, At(21)));
    }

    [TestMethod]
    public void Rows_KeepEachPositionSeparate_ForSomeoneWhoChangesDuringTheDay()
    {
        HomeBoard board = new() { Date = _day, Shifts = [Shift("Sam", At(10), At(14), "Bar", 1), Shift("Sam", At(15), At(19), "Party host", 2)] };

        List<HomePositionGroup> groups = HomeDayRules.Groups(HomeDayRules.Rows(board));

        CollectionAssert.AreEqual(new[] { "Bar", "Party host" }, groups.Select(x => x.Position).ToArray());
        CollectionAssert.AreEqual(new[] { new HomeHeadcount(At(10), At(14), 1) }, groups[0].Headcounts.ToArray());
        CollectionAssert.AreEqual(new[] { new HomeHeadcount(At(15), At(19), 1) }, groups[1].Headcounts.ToArray());
    }

    [TestMethod]
    [DataRow(12, true, DisplayName = "While the board shows them as late")]
    [DataRow(15, false, DisplayName = "Once the shift is over")]
    public void IsOnBoard_LeavesANoShowInTheListOnceTheirShiftHasEnded(int hour, bool expected)
    {
        HomeBoard board = new() { Date = _day, LateAfterMinutes = 15, Shifts = [Shift("Sam", At(10), At(14))] };

        Assert.AreEqual(expected, HomeDayRules.IsOnBoard(Alert(OperationsAlertType.MissedClockIn, "Missed clock-in", "Sam Tester", At(10, 15)), board, At(hour)));
    }

    [TestMethod]
    public void IsOnBoard_LeavesYesterdaysChecklistInTheList()
    {
        HomeBoard board = new() { Date = _day, Checklists = [new HomeChecklist("Closing checks", At(20), 0, 11)] };

        Assert.IsFalse(HomeDayRules.IsOnBoard(Alert(OperationsAlertType.ChecklistMissed, "Closing checks not finished", null, At(-3)), board, At(20, 30)));
        Assert.IsTrue(HomeDayRules.IsOnBoard(Alert(OperationsAlertType.ChecklistMissed, "Closing checks not finished", null, At(20, 15)), board, At(20, 30)));
        Assert.IsFalse(HomeDayRules.IsOnBoard(Alert(OperationsAlertType.KioskOffline, "Closing checks", null, At(20, 15)), board, At(20, 30)));
    }

    private static OperationsAlertView Alert(OperationsAlertType type, string title, string? subject, DateTime raised) =>
        new(Guid.NewGuid(), type, OperationsAlertSeverity.Warning, OperationsAlertStatus.Open, title, null, subject, 1, null, null, raised, raised, 1, null, null, null, null, null, null);
}
