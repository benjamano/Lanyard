using Lanyard.App.Components.Rota;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Tests.Components;

[TestClass]
public class TimesheetTextTests
{
    private static readonly DateOnly Day = new(2026, 12, 21);

    // Everyone is on the rota 12:00-20:00.
    private static TimesheetLine Line(string? clockIn, string? clockOut, bool onRota = true)
    {
        Shift? shift = onRota
            ? new Shift { Id = Guid.NewGuid(), LocationId = 1, UserId = "u", StartUtc = At("12:00"), EndUtc = At("20:00"), IsActive = true, CreateByUserId = "manager" }
            : null;
        TimeEntry? entry = clockIn is null
            ? null
            : new TimeEntry { UserId = "u", LocationId = 1, ClockInUtc = At(clockIn), ClockOutUtc = clockOut is null ? null : At(clockOut) };

        return new TimesheetLine(Day, shift, entry);
    }

    private static DateTime At(string time) => RotaTime.ToUtc(Day, TimeOnly.Parse(time, System.Globalization.CultureInfo.InvariantCulture));

    [TestMethod]
    [DataRow("12:01", "20:06", null)]
    [DataRow("12:02", "19:58", null)]
    [DataRow("12:03", "20:00", "3 min late")]
    [DataRow("12:00", "17:56", "left 2 h 4 min early")]
    [DataRow("12:10", "19:00", "10 min late, left 1 h early")]
    [DataRow("12:00", "20:14", null)]
    [DataRow("12:00", "20:15", "15 min over")]
    [DataRow("12:10", "20:48", "10 min late, 48 min over")]
    [DataRow("12:10", null, "10 min late")]
    public void Difference_SaysHowTheClockedTimeDiffersFromTheRota(string clockIn, string? clockOut, string? expected)
    {
        Assert.AreEqual(expected, Difference(Line(clockIn, clockOut)));
    }

    [TestMethod]
    public void Difference_NothingToCompare_IsNull()
    {
        Assert.IsNull(Difference(Line("12:00", "23:00", onRota: false)));
        Assert.IsNull(Difference(Line(null, null)));
    }

    [TestMethod]
    public void LateOrEarly_LeavesOutStayingOn()
    {
        TimesheetLine line = Line("12:00", "21:00");

        Assert.IsNull(TimesheetText.LateOrEarly(line, [line]));
    }

    [TestMethod]
    public void Difference_ClockedOutForABreak_LooksAtTheFirstAndLastEntryOnly()
    {
        TimesheetLine before = Line("12:10", "15:00");
        TimesheetLine after = Line("15:30", "20:30") with { Shift = before.Shift };
        TimesheetLine[] lines = [before, after];

        Assert.AreEqual("10 min late", TimesheetText.Difference(before, lines));
        Assert.AreEqual("30 min over", TimesheetText.Difference(after, lines));
    }

    private static string? Difference(TimesheetLine line) => TimesheetText.Difference(line, [line]);

    [TestMethod]
    public void Clocked_CoversEveryState()
    {
        Assert.AreEqual("12:01–20:06", TimesheetText.Clocked(Line("12:01", "20:06"), At("21:00")));
        Assert.AreEqual("On the clock since 12:01", TimesheetText.Clocked(Line("12:01", null), At("13:00")));
        Assert.AreEqual("Not clocked in yet", TimesheetText.Clocked(Line(null, null), At("13:00")));
        Assert.AreEqual("No clock-in", TimesheetText.Clocked(Line(null, null), At("21:00")));
    }
}
