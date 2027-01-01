using Lanyard.Infrastructure.Enum;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.GameResults;

/// <summary>
/// The boards start at midnight in the UK whatever the server's own clock is set to: the live server
/// runs on UTC, which is an hour behind the venues all summer.
/// </summary>
[TestClass]
public class HallOfFamePeriodExtensionsTests
{
    // A Wednesday, mid-afternoon in British Summer Time.
    private static readonly DateTime Afternoon = Utc(2026, 8, 26, 14, 30);

    private static DateTime Utc(int year, int month, int day, int hour, int minute = 0) => new(year, month, day, hour, minute, 0, DateTimeKind.Utc);

    private static DateTime? Start(HallOfFamePeriod period, DateTime nowUtc) => period.ToUtcLowerBound(nowUtc);

    [TestMethod]
    public void Today_StartsAtMidnightInTheUk()
    {
        Assert.AreEqual(Utc(2026, 8, 25, 23), Start(HallOfFamePeriod.Today, Afternoon));
        Assert.AreEqual(Utc(2026, 12, 30, 0), Start(HallOfFamePeriod.Today, Utc(2026, 12, 30, 14)));
    }

    [TestMethod]
    public void Today_RollsOverAtMidnightInSummer_NotAnHourLater()
    {
        Assert.AreEqual(Utc(2026, 8, 25, 23), Start(HallOfFamePeriod.Today, Utc(2026, 8, 26, 22, 59)));
        Assert.AreEqual(Utc(2026, 8, 26, 23), Start(HallOfFamePeriod.Today, Utc(2026, 8, 26, 23)));
    }

    [TestMethod]
    public void ThisWeek_StartsOnMonday()
    {
        DateTime monday = Utc(2026, 8, 23, 23);

        Assert.AreEqual(monday, Start(HallOfFamePeriod.ThisWeek, Afternoon));
        Assert.AreEqual(monday, Start(HallOfFamePeriod.ThisWeek, Utc(2026, 8, 24, 8)), "Monday itself");
        Assert.AreEqual(monday, Start(HallOfFamePeriod.ThisWeek, Utc(2026, 8, 30, 22, 59)), "The last minute of Sunday");
        Assert.AreEqual(Utc(2026, 8, 30, 23), Start(HallOfFamePeriod.ThisWeek, Utc(2026, 8, 30, 23)), "The next Monday");
    }

    [TestMethod]
    public void ThisMonth_StartsOnTheFirst()
    {
        Assert.AreEqual(Utc(2026, 7, 31, 23), Start(HallOfFamePeriod.ThisMonth, Afternoon));
        Assert.AreEqual(Utc(2026, 7, 31, 23), Start(HallOfFamePeriod.ThisMonth, Utc(2026, 7, 31, 23)), "Midnight on the 1st");
    }

    // October starts in summer time and ends in winter time.
    [TestMethod]
    public void AMonthTheClocksChangeIn_StillStartsAtItsOwnMidnight()
    {
        Assert.AreEqual(Utc(2026, 9, 30, 23), Start(HallOfFamePeriod.ThisMonth, Utc(2026, 10, 31, 12)));
        Assert.AreEqual(Utc(2027, 3, 1, 0), Start(HallOfFamePeriod.ThisMonth, Utc(2027, 3, 31, 12)));
    }

    // A screen looks again then, so "Today" starts again on time even when nobody is playing.
    [TestMethod]
    public void TheNextRollover_IsTheNextMidnightInTheUk()
    {
        Assert.AreEqual(TimeSpan.FromMinutes(1), HallOfFamePeriodExtensions.UntilNextRollover(Utc(2026, 8, 26, 22, 59)));
        Assert.AreEqual(TimeSpan.FromHours(24), HallOfFamePeriodExtensions.UntilNextRollover(Utc(2026, 8, 26, 23)));
        Assert.AreEqual(TimeSpan.FromHours(25), HallOfFamePeriodExtensions.UntilNextRollover(Utc(2026, 10, 24, 23)), "The day the clocks go back");
    }

    [TestMethod]
    public void AllTime_HasNoStart()
    {
        Assert.IsNull(Start(HallOfFamePeriod.AllTime, Afternoon));
    }

    // Postgres refuses to compare against a time that isn't marked as UTC.
    [TestMethod]
    public void TheStart_IsMarkedAsUtc()
    {
        Assert.AreEqual(DateTimeKind.Utc, Start(HallOfFamePeriod.Today, Afternoon)!.Value.Kind);
    }
}
