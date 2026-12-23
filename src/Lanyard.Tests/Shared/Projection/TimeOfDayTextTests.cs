using Lanyard.Shared.Projection.Shows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Shared.Projection;

[TestClass]
public class TimeOfDayTextTests
{
    [TestMethod]
    [DataRow("21:30", 21, 30)]
    [DataRow("21.30", 21, 30)]
    [DataRow("2130", 21, 30)]
    [DataRow("930", 9, 30)]
    [DataRow("09:05", 9, 5)]
    [DataRow("9:5", 9, 5)]
    [DataRow("9", 9, 0)]
    [DataRow(" 00:00 ", 0, 0)]
    [DataRow("23:59", 23, 59)]
    public void ReadsTwentyFourHourTimes(string text, int hours, int minutes)
    {
        Assert.AreEqual(new TimeOnly(hours, minutes), TimeOfDayText.Parse(text));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("25:00")]
    [DataRow("12:60")]
    [DataRow("9:30 PM")]
    [DataRow("noon")]
    [DataRow("12345")]
    [DataRow("-1:00")]
    public void RejectsAnythingElse(string text)
    {
        Assert.IsNull(TimeOfDayText.Parse(text));
    }

    [TestMethod]
    public void FormatsOnTheTwentyFourHourClock()
    {
        Assert.AreEqual("21:05", TimeOfDayText.Format(new TimeOnly(21, 5)));
    }
}
