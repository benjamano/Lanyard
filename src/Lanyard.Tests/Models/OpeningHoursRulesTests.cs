using Lanyard.Infrastructure.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Models;

[TestClass]
public class OpeningHoursRulesTests
{
    [TestMethod]
    public void IsValid_RefusesEqualTimes() =>
        Assert.IsFalse(OpeningHoursRules.IsValid(new TimeOnly(9, 0), new TimeOnly(9, 0)));

    [TestMethod]
    public void FindOverlap_SpotsOverlappingWindowsOnOneDay()
    {
        Assert.IsNotNull(OpeningHoursRules.FindOverlap([(DayOfWeek.Monday, new TimeOnly(10, 0), new TimeOnly(14, 0)), (DayOfWeek.Monday, new TimeOnly(13, 0), new TimeOnly(18, 0))]));
        Assert.IsNull(OpeningHoursRules.FindOverlap([(DayOfWeek.Monday, new TimeOnly(10, 0), new TimeOnly(14, 0)), (DayOfWeek.Monday, new TimeOnly(14, 0), new TimeOnly(18, 0))]), "Back-to-back windows don't overlap.");
        Assert.IsNull(OpeningHoursRules.FindOverlap([(DayOfWeek.Monday, new TimeOnly(10, 0), new TimeOnly(14, 0)), (DayOfWeek.Tuesday, new TimeOnly(10, 0), new TimeOnly(14, 0))]));
    }

    [TestMethod]
    public void FindOverlap_CountsLateHoursOnTheNextMorning()
    {
        // Saturday until 02:00 overlaps a Sunday window starting at 01:00.
        (DayOfWeek Day, TimeOnly A, TimeOnly B)? overlap = OpeningHoursRules.FindOverlap(
            [(DayOfWeek.Saturday, new TimeOnly(18, 0), new TimeOnly(2, 0)), (DayOfWeek.Sunday, new TimeOnly(1, 0), new TimeOnly(5, 0))]);

        Assert.IsNotNull(overlap);
        Assert.AreEqual(DayOfWeek.Sunday, overlap.Value.Day);
        Assert.IsNull(OpeningHoursRules.FindOverlap(
            [(DayOfWeek.Saturday, new TimeOnly(18, 0), new TimeOnly(2, 0)), (DayOfWeek.Sunday, new TimeOnly(10, 0), new TimeOnly(18, 0))]));
    }
}
