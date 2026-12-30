using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Checklists;

[TestClass]
public class ChecklistRulesTests
{
    // Saturdays: 28 Mar 2026 is GMT (UTC+0), 4 Apr and 17 Oct 2026 are BST (UTC+1).
    private static readonly DateOnly SaturdayGmt = new(2026, 3, 28);
    private static readonly DateOnly SaturdayBst = new(2026, 4, 4);
    private static readonly DateOnly OctoberSaturday = new(2026, 10, 17);

    private static Checklist Checklist(ChecklistDueRule rule = ChecklistDueRule.None, int offset = 0, TimeOnly? time = null,
        ChecklistDays days = ChecklistDays.EveryDay, bool onlyWhenOpen = true) => new()
        {
            CompanyId = 1,
            LocationId = 1,
            Name = "Opening",
            Days = days,
            OnlyWhenOpen = onlyWhenOpen,
            DueRule = rule,
            DueOffsetMinutes = offset,
            DueTime = time
        };

    private static LocationOpeningHours Hours(DayOfWeek day, int opens, int closes, bool active = true) => new()
    {
        LocationId = 1,
        DayOfWeek = day,
        OpensAt = new TimeOnly(opens, 0),
        ClosesAt = new TimeOnly(closes, 0),
        IsActive = active
    };

    private static OpeningCalendar Open(params LocationOpeningHours[] hours) => new(hours, []);

    private static RotaHoliday Closed(DateOnly day) =>
        new() { CompanyId = 1, LocationId = 1, Name = "Refit", Kind = RotaHolidayKind.Closed, StartDate = day, EndDate = day };

    [TestMethod]
    public void AppliesOn_OnlyOnTheChosenDays()
    {
        Checklist weekends = Checklist(days: ChecklistDays.Weekends, onlyWhenOpen: false);

        Assert.IsTrue(ChecklistRules.AppliesOn(weekends, SaturdayGmt, Open()));
        Assert.IsTrue(ChecklistRules.AppliesOn(weekends, SaturdayGmt.AddDays(1), Open()));
        Assert.IsFalse(ChecklistRules.AppliesOn(weekends, SaturdayGmt.AddDays(2), Open()));
    }

    [TestMethod]
    public void AppliesOn_SkipsDaysWithNoOpeningHours_WhenOnlyWhenOpen()
    {
        OpeningCalendar saturdayOnly = Open(Hours(DayOfWeek.Saturday, 10, 18));

        Assert.IsTrue(ChecklistRules.AppliesOn(Checklist(), SaturdayGmt, saturdayOnly));
        Assert.IsFalse(ChecklistRules.AppliesOn(Checklist(), SaturdayGmt.AddDays(1), saturdayOnly));
        Assert.IsTrue(ChecklistRules.AppliesOn(Checklist(onlyWhenOpen: false), SaturdayGmt.AddDays(1), saturdayOnly));
    }

    [TestMethod]
    public void AppliesOn_LocationWithNoOpeningHoursAtAll_CountsAsOpenEveryDay()
    {
        Assert.IsTrue(ChecklistRules.AppliesOn(Checklist(), SaturdayGmt.AddDays(1), Open()));

        // Removed (inactive) windows don't count as hours either.
        Assert.IsTrue(ChecklistRules.AppliesOn(Checklist(), SaturdayGmt.AddDays(1), Open(Hours(DayOfWeek.Saturday, 10, 18, active: false))));
    }

    [TestMethod]
    public void AppliesOn_NeverOnAClosedDay_OrWhenArchived()
    {
        Assert.IsFalse(ChecklistRules.AppliesOn(Checklist(onlyWhenOpen: false), SaturdayGmt, new([], [Closed(SaturdayGmt)])));

        Checklist archived = Checklist(onlyWhenOpen: false);
        archived.IsActive = false;
        Assert.IsFalse(ChecklistRules.AppliesOn(archived, SaturdayGmt, Open()));
    }

    [TestMethod]
    public void DueUtc_AfterOpening_UsesTheFirstWindowOfTheDay_InVenueTime()
    {
        OpeningCalendar hours = Open(Hours(DayOfWeek.Saturday, 14, 18), Hours(DayOfWeek.Saturday, 10, 13));

        // 10:00 + 15 min, venue time. GMT in March, BST in April.
        Assert.AreEqual(new DateTime(2026, 3, 28, 10, 15, 0, DateTimeKind.Utc), ChecklistRules.DueUtc(Checklist(ChecklistDueRule.AfterOpening, 15), SaturdayGmt, hours));
        Assert.AreEqual(new DateTime(2026, 4, 4, 9, 15, 0, DateTimeKind.Utc), ChecklistRules.DueUtc(Checklist(ChecklistDueRule.AfterOpening, 15), SaturdayBst, hours));
    }

    [TestMethod]
    public void DueUtc_BeforeClosing_PastMidnight_IsTheNextMorning()
    {
        OpeningCalendar hours = Open(Hours(DayOfWeek.Saturday, 10, 13), Hours(DayOfWeek.Saturday, 18, 2));

        // Closes 02:00 BST on Sunday 18 Oct = 01:00 UTC; 30 minutes before is 00:30 UTC.
        Assert.AreEqual(new DateTime(2026, 10, 18, 0, 30, 0, DateTimeKind.Utc),
            ChecklistRules.DueUtc(Checklist(ChecklistDueRule.BeforeClosing, 30), OctoberSaturday, hours));
    }

    [TestMethod]
    public void DueUtc_BeforeClosing_ZeroOffset_IsClosingTime()
    {
        Assert.AreEqual(new DateTime(2026, 3, 28, 18, 0, 0, DateTimeKind.Utc),
            ChecklistRules.DueUtc(Checklist(ChecklistDueRule.BeforeClosing, 0), SaturdayGmt, Open(Hours(DayOfWeek.Saturday, 10, 18))));
    }

    [TestMethod]
    public void DueUtc_OpeningRule_OnADayWithNoHours_IsNull()
    {
        Assert.IsNull(ChecklistRules.DueUtc(Checklist(ChecklistDueRule.AfterOpening, 15), SaturdayGmt, Open(Hours(DayOfWeek.Sunday, 10, 18))));
        Assert.IsNull(ChecklistRules.DueUtc(Checklist(ChecklistDueRule.BeforeClosing, 15), SaturdayGmt, Open()));
    }

    [TestMethod]
    public void DueUtc_FixedTime_IsVenueLocal_AndNoneHasNoDueTime()
    {
        Assert.AreEqual(new DateTime(2026, 4, 4, 9, 0, 0, DateTimeKind.Utc),
            ChecklistRules.DueUtc(Checklist(ChecklistDueRule.FixedTime, time: new TimeOnly(10, 0)), SaturdayBst, Open()));
        Assert.IsNull(ChecklistRules.DueUtc(Checklist(), SaturdayBst, Open(Hours(DayOfWeek.Saturday, 10, 18))));
    }

    [TestMethod]
    public void Status_FromTicksAndDueTime()
    {
        DateTime due = new(2026, 3, 28, 10, 15, 0, DateTimeKind.Utc);

        Assert.AreEqual(ChecklistRunStatus.NotStarted, ChecklistRules.Status(0, 3, due, SaturdayGmt, due.AddMinutes(-1)));
        Assert.AreEqual(ChecklistRunStatus.InProgress, ChecklistRules.Status(1, 3, due, SaturdayGmt, due.AddMinutes(-1)));
        Assert.AreEqual(ChecklistRunStatus.Missed, ChecklistRules.Status(2, 3, due, SaturdayGmt, due.AddMinutes(1)));
        Assert.AreEqual(ChecklistRunStatus.Complete, ChecklistRules.Status(3, 3, due, SaturdayGmt, due.AddHours(5)));
        Assert.AreEqual(ChecklistRunStatus.Complete, ChecklistRules.Status(0, 0, due, SaturdayGmt, due.AddHours(5)));
    }

    [TestMethod]
    public void Status_WithoutADueTime_IsMissedOnlyOnceTheVenueDayIsOver()
    {
        // 23:30 BST on 4 Apr is still Saturday at the venue (22:30 UTC); 00:30 BST Sunday is the day after.
        Assert.AreEqual(ChecklistRunStatus.InProgress, ChecklistRules.Status(1, 2, null, SaturdayBst, new DateTime(2026, 4, 4, 22, 30, 0, DateTimeKind.Utc)));
        Assert.AreEqual(ChecklistRunStatus.Missed, ChecklistRules.Status(1, 2, null, SaturdayBst, new DateTime(2026, 4, 4, 23, 30, 0, DateTimeKind.Utc)));
    }

    [TestMethod]
    public void Validate_Checklist()
    {
        Assert.IsNull(ChecklistRules.Validate(Checklist(ChecklistDueRule.AfterOpening, 15)));

        Checklist blank = Checklist();
        blank.Name = "  ";
        Assert.IsNotNull(ChecklistRules.Validate(blank));
        Assert.IsNotNull(ChecklistRules.Validate(Checklist(days: ChecklistDays.None)));
        Assert.IsNotNull(ChecklistRules.Validate(Checklist(ChecklistDueRule.BeforeClosing, -5)));
        Assert.IsNotNull(ChecklistRules.Validate(Checklist(ChecklistDueRule.AfterOpening, ChecklistRules.MaxOffsetMinutes + 1)));
        Assert.IsNotNull(ChecklistRules.Validate(Checklist(ChecklistDueRule.FixedTime)));
        Assert.IsNotNull(ChecklistRules.Validate(Checklist((ChecklistDueRule)99)));
    }

    [TestMethod]
    public void Validate_Task()
    {
        Assert.IsNull(ChecklistRules.Validate(new ChecklistTask { ChecklistId = Guid.NewGuid(), Title = "Fridge temperature", Response = ChecklistResponse.Number, Unit = "°C" }));
        Assert.IsNotNull(ChecklistRules.Validate(new ChecklistTask { ChecklistId = Guid.NewGuid(), Title = " " }));
        Assert.IsNotNull(ChecklistRules.Validate(new ChecklistTask { ChecklistId = Guid.NewGuid(), Title = new string('x', ChecklistRules.MaxTaskTitleLength + 1) }));
        Assert.IsNotNull(ChecklistRules.Validate(new ChecklistTask { ChecklistId = Guid.NewGuid(), Title = "Temp", Response = ChecklistResponse.Number, Unit = "degrees celsius" }));
        Assert.IsNotNull(ChecklistRules.Validate(new ChecklistTask { ChecklistId = Guid.NewGuid(), Title = "Temp", Response = (ChecklistResponse)9 }));
    }

    [TestMethod]
    public void Labels_ReadNaturally()
    {
        Assert.AreEqual("Every day", ChecklistRules.DaysLabel(ChecklistDays.EveryDay));
        Assert.AreEqual("Weekdays", ChecklistRules.DaysLabel(ChecklistDays.Weekdays));
        Assert.AreEqual("Mon, Wed, Fri", ChecklistRules.DaysLabel(ChecklistDays.Monday | ChecklistDays.Wednesday | ChecklistDays.Friday));
        Assert.AreEqual("Weekends", ChecklistRules.DaysLabel(ChecklistDays.Saturday | ChecklistDays.Sunday));
        Assert.AreEqual("Tue, Sat", ChecklistRules.DaysLabel(ChecklistDays.Saturday | ChecklistDays.Tuesday));

        Assert.AreEqual("15 min after opening", ChecklistRules.DueLabel(Checklist(ChecklistDueRule.AfterOpening, 15)));
        Assert.AreEqual("By closing", ChecklistRules.DueLabel(Checklist(ChecklistDueRule.BeforeClosing, 0)));
        Assert.AreEqual("1 hr 30 min before closing", ChecklistRules.DueLabel(Checklist(ChecklistDueRule.BeforeClosing, 90)));
        Assert.AreEqual("By 10:00", ChecklistRules.DueLabel(Checklist(ChecklistDueRule.FixedTime, time: new TimeOnly(10, 0))));
        Assert.AreEqual("No set time", ChecklistRules.DueLabel(Checklist()));
    }

    [TestMethod]
    public void Check_BothEndsAreIncluded_AndAnOpenEndIsNoLimit()
    {
        Assert.AreEqual(ChecklistReadingStatus.InRange, ChecklistRules.Check(0m, 0m, 5m));
        Assert.AreEqual(ChecklistReadingStatus.InRange, ChecklistRules.Check(5m, 0m, 5m));
        Assert.AreEqual(ChecklistReadingStatus.TooLow, ChecklistRules.Check(-0.01m, 0m, 5m));
        Assert.AreEqual(ChecklistReadingStatus.TooHigh, ChecklistRules.Check(5.01m, 0m, 5m));

        Assert.AreEqual(ChecklistReadingStatus.InRange, ChecklistRules.Check(-40m, null, 5m), "No lowest: any cold reading is fine.");
        Assert.AreEqual(ChecklistReadingStatus.TooHigh, ChecklistRules.Check(8m, null, 5m));
        Assert.AreEqual(ChecklistReadingStatus.TooLow, ChecklistRules.Check(60m, 63m, null));
        Assert.AreEqual(ChecklistReadingStatus.NoRange, ChecklistRules.Check(8m, null, null));
    }

    [TestMethod]
    public void RangeText_ReadsNaturally()
    {
        Assert.AreEqual("0–5 °C", ChecklistRules.RangeText(0m, 5m, "°C"));
        Assert.AreEqual("at most 5 °C", ChecklistRules.RangeText(null, 5m, "°C"));
        Assert.AreEqual("at least 63 °C", ChecklistRules.RangeText(63m, null, "°C"));
        Assert.AreEqual("-18.5–-15", ChecklistRules.RangeText(-18.5m, -15m, null));
        Assert.AreEqual("exactly 7 pH", ChecklistRules.RangeText(7m, 7m, "pH"));
        Assert.IsNull(ChecklistRules.RangeText(null, null, "°C"));
        Assert.AreEqual("8.25 °C", ChecklistRules.ReadingText(8.25m, "°C"));
    }

    [TestMethod]
    public void ValidateTask_ChecksTheRange()
    {
        static ChecklistTask Task(ChecklistResponse response, decimal? min, decimal? max) =>
            new() { ChecklistId = Guid.NewGuid(), Title = "Fridge", Response = response, MinReading = min, MaxReading = max };

        Assert.IsNull(ChecklistRules.Validate(Task(ChecklistResponse.Number, 0m, 5m)));
        Assert.IsNull(ChecklistRules.Validate(Task(ChecklistResponse.Number, null, 5m)));
        Assert.IsNull(ChecklistRules.Validate(Task(ChecklistResponse.Number, 5m, 5m)));
        StringAssert.Contains(ChecklistRules.Validate(Task(ChecklistResponse.Number, 6m, 5m)), "can't be above");
        StringAssert.Contains(ChecklistRules.Validate(Task(ChecklistResponse.Number, 0.001m, 5m)), "two decimal places");
        StringAssert.Contains(ChecklistRules.Validate(Task(ChecklistResponse.Tick, null, 5m)), "Only a number reading");
        StringAssert.Contains(ChecklistRules.Validate(new ChecklistTask
        {
            ChecklistId = Guid.NewGuid(), Title = "Fridge", Response = ChecklistResponse.Number, ReadingAlert = (ChecklistReadingAlert)9
        }), "outside the range");
    }
}
