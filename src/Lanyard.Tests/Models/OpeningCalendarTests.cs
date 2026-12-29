using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Models;

[TestClass]
public class OpeningCalendarTests
{
    // Saturday 17 October 2026 and the Sunday after.
    private static readonly DateOnly Saturday = new(2026, 10, 17);
    private static readonly DateOnly Sunday = new(2026, 10, 18);

    private static LocationOpeningHours Day(DayOfWeek day, int openHour, int closeHour, bool isActive = true, OpeningHoursWeek week = OpeningHoursWeek.Usual) => new()
    {
        LocationId = 1,
        Week = week,
        DayOfWeek = day,
        OpensAt = new TimeOnly(openHour, 0),
        ClosesAt = new TimeOnly(closeHour, 0),
        IsActive = isActive
    };

    private static IEnumerable<LocationOpeningHours> Every(int openHour, int closeHour, OpeningHoursWeek week = OpeningHoursWeek.Usual) =>
        Enum.GetValues<DayOfWeek>().Select(x => Day(x, openHour, closeHour, week: week));

    private static RotaHoliday Holiday(RotaHolidayKind kind, DateOnly from, DateOnly to, string name = "Holiday") => new()
    {
        CompanyId = 1,
        LocationId = 1,
        Name = name,
        Kind = kind,
        StartDate = from,
        EndDate = to
    };

    private static OpeningCalendar Calendar(params LocationOpeningHours[] hours) => new(hours, []);

    // Usual week 10:00-14:00, holiday week 9:00-18:00.
    private static OpeningCalendar TwoWeeks(params RotaHoliday[] holidays) =>
        new([.. Every(10, 14), .. Every(9, 18, OpeningHoursWeek.Holiday)], holidays);

    private static DateTime At(DateOnly date, int hour, int minute = 0) => date.ToDateTime(new TimeOnly(hour, minute));

    private static int OpensHour(OpeningCalendar opening, DateOnly date) => opening.On(date).Single().OpensAt.Hour;

    [TestMethod]
    public void IsOpen_IncludesOpeningAndExcludesClosingTime()
    {
        OpeningCalendar opening = Calendar(Day(DayOfWeek.Saturday, 10, 22));

        Assert.IsFalse(opening.IsOpen(At(Saturday, 9, 59)));
        Assert.IsTrue(opening.IsOpen(At(Saturday, 10, 0)));
        Assert.IsTrue(opening.IsOpen(At(Saturday, 21, 59)));
        Assert.IsFalse(opening.IsOpen(At(Saturday, 22, 0)));
    }

    [TestMethod]
    public void IsOpen_IsClosedOnADayWithNoRow()
    {
        OpeningCalendar opening = Calendar(Day(DayOfWeek.Saturday, 10, 22));

        Assert.IsFalse(opening.IsOpen(At(Sunday, 12, 0)));
    }

    [TestMethod]
    public void IsOpen_IgnoresRemovedWindows()
    {
        OpeningCalendar opening = Calendar(Day(DayOfWeek.Saturday, 10, 22, isActive: false));

        Assert.IsFalse(opening.IsOpen(At(Saturday, 12, 0)), "A soft-deleted window must not keep the venue open.");
    }

    [TestMethod]
    public void IsOpen_IsClosedBetweenTwoWindowsOnTheSameDay()
    {
        OpeningCalendar opening = Calendar(Day(DayOfWeek.Saturday, 11, 14), Day(DayOfWeek.Saturday, 17, 22));

        Assert.IsTrue(opening.IsOpen(At(Saturday, 12, 0)));
        Assert.IsFalse(opening.IsOpen(At(Saturday, 15, 0)), "Shut between lunch and dinner.");
        Assert.IsTrue(opening.IsOpen(At(Saturday, 18, 0)));
    }

    [TestMethod]
    public void IsOpen_CarriesLateHoursIntoTheNextMorning()
    {
        // Saturday 18:00 until 02:00 on Sunday; Sunday itself is closed.
        OpeningCalendar opening = Calendar(Day(DayOfWeek.Saturday, 18, 2));

        Assert.IsTrue(opening.IsOpen(At(Saturday, 23, 30)));
        Assert.IsTrue(opening.IsOpen(At(Sunday, 1, 59)), "Saturday's late hours run on into Sunday morning.");
        Assert.IsFalse(opening.IsOpen(At(Sunday, 2, 0)));
        Assert.IsFalse(opening.IsOpen(At(Saturday, 3, 0)), "Friday had no late hours, so early Saturday is closed.");
    }

    [TestMethod]
    public void IsOpen_WrapsFromSundayToMonday()
    {
        OpeningCalendar opening = Calendar(Day(DayOfWeek.Sunday, 20, 1));

        Assert.IsTrue(opening.IsOpen(At(new DateOnly(2026, 10, 19), 0, 30)));
    }

    [TestMethod]
    public void IsOpen_IgnoresARowWithEqualTimes()
    {
        OpeningCalendar opening = Calendar(Day(DayOfWeek.Saturday, 9, 9));

        Assert.IsFalse(opening.IsOpen(At(Saturday, 9, 0)));
    }

    [TestMethod]
    public void On_UsesTheHolidayWeekFromTheFirstDayOfASchoolHolidayToTheLast()
    {
        // The Christmas holidays, over New Year.
        OpeningCalendar opening = TwoWeeks(Holiday(RotaHolidayKind.SchoolHoliday, new(2026, 12, 19), new(2027, 1, 4)));

        Assert.AreEqual(10, OpensHour(opening, new(2026, 12, 18)));
        Assert.AreEqual(9, OpensHour(opening, new(2026, 12, 19)));
        Assert.AreEqual(9, OpensHour(opening, new(2026, 12, 31)));
        Assert.AreEqual(9, OpensHour(opening, new(2027, 1, 1)));
        Assert.AreEqual(9, OpensHour(opening, new(2027, 1, 4)));
        Assert.AreEqual(10, OpensHour(opening, new(2027, 1, 5)));
    }

    [TestMethod]
    public void On_IsClosedOnAClosedDayInsideASchoolHoliday()
    {
        OpeningCalendar opening = TwoWeeks(
            Holiday(RotaHolidayKind.SchoolHoliday, new(2026, 12, 19), new(2027, 1, 4)),
            Holiday(RotaHolidayKind.BankHoliday, new(2027, 1, 1), new(2027, 1, 1)),
            Holiday(RotaHolidayKind.Closed, new(2026, 12, 31), new(2027, 1, 1), "New Year"));

        Assert.AreEqual(1, opening.On(new(2026, 12, 30)).Count);
        Assert.AreEqual(0, opening.On(new(2026, 12, 31)).Count);
        Assert.AreEqual(0, opening.On(new(2027, 1, 1)).Count, "Closed beats a bank holiday on the same day.");
        Assert.AreEqual(1, opening.On(new(2027, 1, 2)).Count);
        Assert.AreEqual("New Year", opening.ClosedDay(new(2027, 1, 1))?.Name);
        Assert.IsNull(opening.ClosedDay(new(2027, 1, 2)));
        Assert.IsFalse(opening.IsOpen(At(new(2026, 12, 31), 12)));
    }

    [TestMethod]
    public void On_UsesTheHolidayWeeksOwnWeekdayOnABankHoliday()
    {
        // A Monday staffed like a Sunday still opens at the holiday week's Monday hours.
        RotaHoliday bank = Holiday(RotaHolidayKind.BankHoliday, new(2027, 5, 3), new(2027, 5, 3));
        bank.StaffLike = DayOfWeek.Sunday;
        OpeningCalendar opening = new(
            [.. Every(10, 14), Day(DayOfWeek.Monday, 8, 18, week: OpeningHoursWeek.Holiday), Day(DayOfWeek.Sunday, 11, 16, week: OpeningHoursWeek.Holiday)], [bank]);

        Assert.AreEqual(8, OpensHour(opening, new(2027, 5, 3)));
        Assert.AreEqual(10, OpensHour(opening, new(2027, 5, 10)));
    }

    [TestMethod]
    public void On_KeepsTheUsualWeekWhenThereIsNoHolidayWeek()
    {
        OpeningCalendar opening = new(Every(10, 14), [Holiday(RotaHolidayKind.SchoolHoliday, Saturday, Sunday)]);

        Assert.AreEqual(10, OpensHour(opening, Saturday));
    }

    [TestMethod]
    public void On_IsClosedOnADayMissingFromTheHolidayWeek()
    {
        OpeningCalendar opening = new(
            [.. Every(10, 14), Day(DayOfWeek.Saturday, 9, 18, week: OpeningHoursWeek.Holiday)], [Holiday(RotaHolidayKind.SchoolHoliday, Saturday, Sunday)]);

        Assert.AreEqual(0, opening.On(Sunday).Count, "The holiday week is used whole, not topped up from the usual one.");
    }

    [TestMethod]
    public void On_IgnoresARemovedHoliday()
    {
        RotaHoliday removed = Holiday(RotaHolidayKind.Closed, Saturday, Saturday);
        removed.IsActive = false;

        Assert.AreEqual(10, OpensHour(TwoWeeks(removed), Saturday));
    }

    [TestMethod]
    public void IsOpen_FinishesTheNightBeforeAClosedDay()
    {
        OpeningCalendar opening = new(Every(18, 2), [Holiday(RotaHolidayKind.Closed, Sunday, Sunday)]);

        Assert.IsTrue(opening.IsOpen(At(Sunday, 1)), "Saturday night's hours.");
        Assert.IsFalse(opening.IsOpen(At(Sunday, 20)));
        Assert.IsFalse(opening.IsOpen(At(Sunday.AddDays(1), 1)), "Sunday never opened.");
    }

    [TestMethod]
    public void IsOpen_TakesTheNightBeforesHoursFromTheWeekThatDayWasIn()
    {
        // The holiday ends on Saturday, whose late hours run into an ordinary Sunday.
        OpeningCalendar opening = new([.. Every(10, 14), .. Every(18, 2, OpeningHoursWeek.Holiday)], [Holiday(RotaHolidayKind.SchoolHoliday, Saturday, Saturday)]);

        Assert.IsTrue(opening.IsOpen(At(Sunday, 1)));
        Assert.IsTrue(opening.IsOpen(At(Sunday, 11)));
        Assert.IsFalse(opening.IsOpen(At(Sunday, 20)));
    }

    [TestMethod]
    public void On_ChangesAtUkMidnightInSummer()
    {
        // 23:30 UTC on 31 August is already 1 September in the UK.
        OpeningCalendar opening = TwoWeeks(Holiday(RotaHolidayKind.SchoolHoliday, new(2027, 7, 22), new(2027, 8, 31)));

        Assert.AreEqual(9, OpensHour(opening, RotaTime.LocalDate(new DateTime(2027, 8, 31, 22, 30, 0, DateTimeKind.Utc))));
        Assert.AreEqual(10, OpensHour(opening, RotaTime.LocalDate(new DateTime(2027, 8, 31, 23, 30, 0, DateTimeKind.Utc))));
    }
}
