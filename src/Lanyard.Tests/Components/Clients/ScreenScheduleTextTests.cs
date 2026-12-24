using Lanyard.App.Components.Clients;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Components.Clients;

[TestClass]
public class ScreenScheduleTextTests
{
    private static ClientProjectionScheduleSlot Slot(ShowDays days, int from, int to, bool active = true) => new()
    {
        Days = (int)days,
        StartTime = new TimeOnly(from, 0),
        EndTime = new TimeOnly(to, 30),
        IsActive = active
    };

    [TestMethod]
    public void Describe_ListsUpToTwoTimes_ThenCounts()
    {
        Assert.AreEqual("No set times", ScreenScheduleText.Describe([Slot(ShowDays.Every, 9, 10, active: false)]));
        Assert.AreEqual("Sat and Sun 10:00 to 16:30", ScreenScheduleText.Describe([Slot(ShowDays.Weekends, 10, 16)]));
        Assert.AreEqual("Every day 09:00 to 10:30; Mon, Wed and Fri 12:00 to 13:30",
            ScreenScheduleText.Describe([Slot(ShowDays.Every, 9, 10), Slot(ShowDays.Monday | ShowDays.Wednesday | ShowDays.Friday, 12, 13)]));
        Assert.AreEqual("3 set times",
            ScreenScheduleText.Describe([Slot(ShowDays.Every, 9, 10), Slot(ShowDays.Every, 11, 12), Slot(ShowDays.Weekdays, 13, 14)]));
    }
}
