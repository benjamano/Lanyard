using Lanyard.App.Components.Rota;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Components;

// What each day of the My shifts calendar shows.
[TestClass]
public class ShiftCalendarMonthTests
{
    private static readonly DateOnly Today = new(2026, 12, 24);

    private static Shift ShiftOn(DateOnly day, int from = 10, int to = 18, int minute = 0) => new()
    {
        Id = Guid.NewGuid(),
        LocationId = 1,
        StartUtc = RotaTime.ToUtc(day, new TimeOnly(from, minute)),
        EndUtc = RotaTime.ToUtc(day, new TimeOnly(to, minute)),
        CreateByUserId = "manager",
        StaffPosition = new StaffPosition { CompanyId = 1, Name = "Marshal" }
    };

    private static TimeEntry EntryOn(DateOnly day, int from, int? to) => new()
    {
        Id = Guid.NewGuid(),
        UserId = "u",
        LocationId = 1,
        ClockInUtc = RotaTime.ToUtc(day, new TimeOnly(from, 0)),
        ClockOutUtc = to is int end ? RotaTime.ToUtc(day, new TimeOnly(end, 0)) : null
    };

    private static ShiftCalendarMonth Build(DateOnly month, List<Shift>? shifts = null, List<TimeEntry>? entries = null, List<OpenShiftView>? open = null) =>
        ShiftCalendarMonth.Build(month, Today, shifts ?? [], entries ?? [], open ?? []);

    [TestMethod]
    [DataRow(2026, 12, "2026-11-30", "2027-01-03", 35)]
    [DataRow(2027, 2, "2027-02-01", "2027-02-28", 28)]
    [DataRow(2027, 5, "2027-04-26", "2027-06-06", 42)]
    public void Grid_IsWholeWeeks_FromMonday(int year, int month, string from, string to, int days)
    {
        ShiftCalendarMonth calendar = Build(new DateOnly(year, month, 15));

        Assert.AreEqual(DateOnly.Parse(from), calendar.Days[0].Date);
        Assert.AreEqual(DateOnly.Parse(to), calendar.Days[^1].Date);
        Assert.HasCount(days, calendar.Days);
        Assert.AreEqual((calendar.Days[0].Date, calendar.Days[^1].Date), ShiftCalendarMonth.Range(new DateOnly(year, month, 15)));
    }

    [TestMethod]
    public void Shift_ShowsItsTimes_OnTheDayItStarts()
    {
        DateOnly day = new(2026, 12, 25);
        Shift overnight = ShiftOn(day, 22, 23);
        overnight.EndUtc = RotaTime.ToUtc(day.AddDays(1), new TimeOnly(2, 0));

        ShiftCalendarMonth calendar = Build(Today, [overnight]);

        Assert.AreEqual(ShiftCalendarDayKind.Shift, calendar.Day(day).Kind);
        Assert.AreEqual("22–02", calendar.Day(day).Label);
        Assert.AreEqual(ShiftCalendarDayKind.None, calendar.Day(day.AddDays(1)).Kind);
    }

    [TestMethod]
    public void SummerShift_IsInVenueTime()
    {
        DateOnly day = new(2027, 6, 30);
        Shift late = ShiftOn(day, 0, 8);

        Assert.AreEqual("00–08", Build(day, [late]).Day(day).Label);
    }

    [TestMethod]
    public void TwoShiftsInADay_AreCounted()
    {
        DateOnly day = new(2026, 12, 28);

        Assert.AreEqual("2 shifts", Build(Today, [ShiftOn(day, 9, 12), ShiftOn(day, 17, 21)]).Day(day).Label);
    }

    [TestMethod]
    public void PastDay_ShowsHoursWorked_NotThePlannedShift()
    {
        DateOnly day = new(2026, 12, 22);
        ShiftCalendarDay past = Build(Today, [ShiftOn(day)], [EntryOn(day, 10, 13), EntryOn(day, 14, 18)]).Day(day);

        Assert.AreEqual(ShiftCalendarDayKind.Worked, past.Kind);
        Assert.AreEqual("7 h", past.Label);
        Assert.IsEmpty(past.ShiftsToShow);
    }

    [TestMethod]
    public void PastDayNeverClockedOut_KeepsTheShift()
    {
        DateOnly day = new(2026, 12, 22);
        ShiftCalendarDay past = Build(Today, [ShiftOn(day)], [EntryOn(day, 10, null)]).Day(day);

        Assert.AreEqual("10–18", past.Label);
        Assert.HasCount(1, past.ShiftsToShow);
        Assert.HasCount(1, past.Entries);
    }

    [TestMethod]
    public void PastShiftNobodyClockedFor_StillShowsItsTimes()
    {
        DateOnly day = new(2026, 12, 22);
        ShiftCalendarDay past = Build(Today, [ShiftOn(day)]).Day(day);

        Assert.AreEqual(ShiftCalendarDayKind.Shift, past.Kind);
        Assert.AreEqual("10–18", past.Label);
    }

    [TestMethod]
    public void Today_ShowsTheShift_EvenWhenClockedIn()
    {
        ShiftCalendarDay today = Build(Today, [ShiftOn(Today)], [EntryOn(Today, 10, null)]).Day(Today);

        Assert.AreEqual(ShiftCalendarDayKind.Shift, today.Kind);
        Assert.HasCount(1, today.ShiftsToShow);
        Assert.HasCount(1, today.Entries);
    }

    [TestMethod]
    public void OnTheClockWithNoShift_SaysNow()
    {
        Assert.AreEqual("Now", Build(Today, entries: [EntryOn(Today, 10, null)]).Day(Today).Label);
    }

    [TestMethod]
    public void OpenShifts_OnlyTheOnesTheyCouldWorkOrAskedFor()
    {
        DateOnly could = new(2026, 12, 31);
        DateOnly cant = new(2026, 12, 30);
        DateOnly asked = new(2026, 12, 29);
        ShiftClaim claim = new() { ShiftId = Guid.NewGuid(), UserId = "u", Kind = ShiftClaimKind.Pickup };

        ShiftCalendarMonth calendar = Build(Today, open:
        [
            new OpenShiftView(ShiftOn(could, 18, 22), true, null, null),
            new OpenShiftView(ShiftOn(cant), true, null, "You're already working then"),
            new OpenShiftView(ShiftOn(asked), true, claim, null)
        ]);

        Assert.AreEqual(ShiftCalendarDayKind.Open, calendar.Day(could).Kind);
        Assert.AreEqual("Open", calendar.Day(could).Label);
        Assert.AreEqual(ShiftCalendarDayKind.None, calendar.Day(cant).Kind);
        Assert.AreEqual("Asked", calendar.Day(asked).Label);
    }

    [TestMethod]
    public void ReadOut_SaysTheWholeDay()
    {
        DateOnly open = new(2026, 12, 31);
        ShiftCalendarMonth calendar = Build(Today, [ShiftOn(Today)], open: [new OpenShiftView(ShiftOn(open, 18, 22), true, null, null)]);

        Assert.AreEqual("Thursday 24 December, today, shift 10:00 to 18:00, Marshal", calendar.Day(Today).ReadOut);
        Assert.AreEqual("Thursday 31 December, open shift 18:00 to 22:00, Marshal", calendar.Day(open).ReadOut);
        Assert.AreEqual("Wednesday 23 December, no shift", calendar.Day(new DateOnly(2026, 12, 23)).ReadOut);
    }

    [TestMethod]
    public void FirstDayToShow_IsToday_ThenTheFirstDayWithSomething_ThenThe1st()
    {
        DateOnly january = new(2027, 1, 1);
        DateOnly shiftDay = new(2027, 1, 6);

        Assert.AreEqual(Today, Build(Today, [ShiftOn(new DateOnly(2026, 12, 25))]).FirstDayToShow);
        Assert.AreEqual(shiftDay, Build(january, [ShiftOn(new DateOnly(2026, 12, 31)), ShiftOn(shiftDay)]).FirstDayToShow);
        Assert.AreEqual(january, Build(january).FirstDayToShow);
    }
}
