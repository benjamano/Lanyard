using Lanyard.Application.Services.Home;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.Enum;

namespace Lanyard.Tests.Services.Home;

[TestClass]
public class HomeStaffRulesTests
{
    // A Saturday in winter, so venue time is UTC.
    private static readonly DateOnly _day = new(2027, 1, 16);
    private static readonly HomeOverdueCourse _overdue = new(Guid.NewGuid(), "Food hygiene level 2", new DateTime(2027, 1, 9, 12, 0, 0, DateTimeKind.Utc));

    private static DateTime At(int hour, int minute = 0, int day = 0) => RotaTime.StartOfDayUtc(_day.AddDays(day)).AddHours(hour).AddMinutes(minute);

    private static PublishedShift Shift(DateTime start, DateTime end) => new(Guid.NewGuid(), start, end, 30, "Party host", 1, "Riverside");

    private static HomeHeadline Headline(DateTime now, IReadOnlyList<PublishedShift> shifts, DateTime? since = null, HomeOverdueCourse? overdue = null, bool showsShifts = true) =>
        HomeStaffRules.Headline(now, showsShifts, shifts, since, overdue, "Saturday 16 January");

    [TestMethod]
    public void BeforeAShift_CountsDownToIt_EvenWithTrainingOverdue()
    {
        PublishedShift shift = Shift(At(14), At(20));

        HomeHeadline headline = Headline(At(11, 24), [shift], overdue: _overdue);

        Assert.AreEqual("You start in 2 h 36 min", headline.Title);
        Assert.AreEqual("14:00–20:00, Party host", headline.Lines.Single());
        Assert.AreEqual(shift, headline.Shift);
    }

    [TestMethod]
    public void OnShift_CountsDownToTheEnd_AndSaysWhenTheyClockedIn()
    {
        HomeHeadline headline = Headline(At(16, 10), [Shift(At(14), At(20))], since: At(13, 56));

        Assert.AreEqual("You finish in 3 h 50 min", headline.Title);
        Assert.AreEqual("Clocked in at 13:56", headline.Lines.Single());
    }

    [TestMethod]
    public void ShiftOverButStillClockedIn_ComesBeforeTheNextShift()
    {
        HomeHeadline headline = Headline(At(20, 12), [Shift(At(14), At(20)), Shift(At(21), At(23))], since: At(13, 56));

        Assert.AreEqual(HomeHeadlineKind.StillClockedIn, headline.Kind);
        Assert.AreEqual("Clocked in at 13:56, shift ended at 20:00", headline.Lines[0]);
        Assert.IsNull(headline.Shift);
    }

    [TestMethod]
    public void ClockedInEarlyForASecondShift_IsNotStillClockedInFromTheFirst()
    {
        HomeHeadline headline = Headline(At(16, 50), [Shift(At(9), At(12)), Shift(At(17), At(20))], since: At(16, 45));

        Assert.AreEqual("You start in 10 min", headline.Title);
    }

    [TestMethod]
    public void ForgottenClockOutFromYesterday_IsStillFlagged()
    {
        HomeHeadline headline = Headline(At(9), [Shift(At(14, day: -1), At(20, day: -1))], since: At(14, day: -1));

        Assert.AreEqual(HomeHeadlineKind.StillClockedIn, headline.Kind);
    }

    [TestMethod]
    public void DayOff_ShowsOverdueTrainingBeforeTheNextShift()
    {
        HomeHeadline headline = Headline(At(10), [Shift(At(14, day: 2), At(20, day: 2))], overdue: _overdue);

        Assert.AreEqual("Food hygiene level 2 is overdue", headline.Title);
        Assert.AreEqual("Due 9 January", headline.Lines.Single());
    }

    [TestMethod]
    public void OverdueTraining_InSummer_ShowsTheDayItWasDueAndNotTheDayAfter()
    {
        // Due dates are kept as the last moment of the day in UTC, which is already the next day in British Summer Time.
        HomeOverdueCourse overdue = new(Guid.NewGuid(), "Fire safety", new DateTime(2027, 7, 9, 0, 0, 0, DateTimeKind.Utc).AddDays(1).AddTicks(-1));

        HomeHeadline headline = Headline(new DateTime(2027, 7, 17, 9, 0, 0, DateTimeKind.Utc), [], overdue: overdue);

        Assert.AreEqual("Due 9 July", headline.Lines.Single());
    }

    [TestMethod]
    [DataRow(1, "Next shift tomorrow at 14:00")]
    [DataRow(2, "Next shift on Monday at 14:00")]
    [DataRow(9, "Next shift on Monday 25 January at 14:00")]
    public void DayOff_NamesTheDayOfTheNextShift(int days, string expected)
    {
        Assert.AreEqual(expected, Headline(At(10), [Shift(At(14, day: days), At(20, day: days))]).Title);
    }

    [TestMethod]
    public void NothingComingUp_SaysSo_AndSaysOnlyTheDateWhereThereIsNoRota()
    {
        Assert.AreEqual("No shifts coming up", Headline(At(21), [Shift(At(14), At(20))]).Title);
        Assert.AreEqual("Saturday 16 January", Headline(At(21), [], showsShifts: false).Title);
    }

    [TestMethod]
    [DataRow(20, "1 min")]
    [DataRow(45 * 60, "45 min")]
    [DataRow(3 * 3600, "3 h")]
    [DataRow(3 * 3600 + 1, "3 h 1 min")]
    public void Length_RoundsUp(int seconds, string expected)
    {
        Assert.AreEqual(expected, HomeStaffRules.Length(TimeSpan.FromSeconds(seconds)));
    }

    // Words 30 wide, bars and the line in percent of the row.
    [TestMethod]
    [DataRow(20, 80, null, 20, false, DisplayName = "No line: at the start of the bar")]
    [DataRow(20, 80, 60d, 20, false, DisplayName = "Line past the words")]
    [DataRow(20, 80, 35d, 35, false, DisplayName = "Line through the words: after it")]
    [DataRow(50, 90, 70d, 20, true, DisplayName = "No room after the line: left of the bar")]
    [DataRow(10, 50, 30d, 50, true, DisplayName = "No room on the left either: right of the bar")]
    [DataRow(60, 75, null, 30, true, DisplayName = "Short bar: beside it")]
    [DataRow(60, 75, 40d, 60, false, DisplayName = "Nowhere is clear: stays put")]
    public void PlaceWords_KeepsTheTimesClearOfTheLine(double start, double end, double? now, double left, bool outside)
    {
        Assert.AreEqual(new HomeWordsPlace(left, outside), HomeStaffRules.PlaceWords(start, end, now, 30));
    }
}
