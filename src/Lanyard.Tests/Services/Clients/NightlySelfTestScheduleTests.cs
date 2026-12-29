using Lanyard.Application.Services.Clients;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Enum;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Clients;

[TestClass]
public class NightlySelfTestScheduleTests
{
    private static readonly DateTime Night = new(2026, 12, 28, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Due = Night.AddHours(4).AddMinutes(5);

    private static Client Kiosk(bool afterRestart = true, bool restarts = true, RestartIntervalUnit unit = RestartIntervalUnit.Day, int every = 1) => new()
    {
        Name = "Arena PC",
        NightlyTestEnabled = true,
        NightlyTestAfterRestart = afterRestart,
        NightlyTestTime = new TimeOnly(4, 30),
        AutoRestartEnabled = restarts,
        AutoRestartIntervalUnit = unit,
        AutoRestartIntervalCount = every,
        AutoRestartTimeOfDay = new TimeOnly(4, 0)
    };

    [TestMethod]
    public void AfterADailyRestart_ItsDueFiveMinutesLater()
    {
        Assert.AreEqual(Due, NightlySelfTestSchedule.LatestDueUtc(Kiosk(), null, Night.AddHours(6)));
        Assert.AreEqual(Due.AddDays(-1), NightlySelfTestSchedule.LatestDueUtc(Kiosk(), null, Due.AddSeconds(-1)), "Restarted, but not five minutes ago");
    }

    [TestMethod]
    public void WithItsOwnTime_OrNoRestartToFollow_ItsDueThen()
    {
        DateTime own = Night.AddHours(4).AddMinutes(30);

        Assert.AreEqual(own, NightlySelfTestSchedule.LatestDueUtc(Kiosk(afterRestart: false), null, Night.AddHours(6)));
        Assert.AreEqual(own, NightlySelfTestSchedule.LatestDueUtc(Kiosk(restarts: false), null, Night.AddHours(6)));
    }

    [TestMethod]
    public void ItsTimeIsTheVenues_InSummerToo()
    {
        DateTime summer = new(2026, 7, 1, 6, 0, 0, DateTimeKind.Utc);

        Assert.AreEqual(new DateTime(2026, 7, 1, 3, 30, 0), NightlySelfTestSchedule.LatestDueUtc(Kiosk(afterRestart: false), null, summer));
    }

    [TestMethod]
    [DataRow(RestartIntervalUnit.Week, 1)]
    [DataRow(RestartIntervalUnit.Day, 2)]
    public void AfterARestartThatIsntDaily_ItFollowsTheOneThatHappened(RestartIntervalUnit unit, int every)
    {
        Client kiosk = Kiosk(unit: unit, every: every);
        DateTime restarted = Night.AddHours(4).AddMinutes(1);

        Assert.IsTrue(NightlySelfTestSchedule.NeedsLastRestart(kiosk));
        Assert.IsNull(NightlySelfTestSchedule.LatestDueUtc(kiosk, null, Night.AddHours(6)), "No restart last night");
        Assert.IsNull(NightlySelfTestSchedule.LatestDueUtc(kiosk, restarted, restarted.AddMinutes(4)));
        Assert.AreEqual(restarted.AddMinutes(5), NightlySelfTestSchedule.LatestDueUtc(kiosk, restarted, restarted.AddMinutes(6)));
    }

    [TestMethod]
    [DataRow(NightlySelfTestBlock.None, 0, NightlySelfTestStep.Run)]
    [DataRow(NightlySelfTestBlock.None, 59, NightlySelfTestStep.Run)]
    [DataRow(NightlySelfTestBlock.LaserGame, 0, NightlySelfTestStep.Wait)]
    [DataRow(NightlySelfTestBlock.LaserGame, 59, NightlySelfTestStep.Wait)]
    [DataRow(NightlySelfTestBlock.LaserGame, 60, NightlySelfTestStep.Skip)]
    [DataRow(NightlySelfTestBlock.Offline, 60, NightlySelfTestStep.Skip)]
    [DataRow(NightlySelfTestBlock.Offline, 91, NightlySelfTestStep.None)]
    [DataRow(NightlySelfTestBlock.None, 91, NightlySelfTestStep.None)]
    public void Decide_WaitsAnHour_ThenSkips_AndNeverRunsInTheMorning(NightlySelfTestBlock block, int minutesLate, NightlySelfTestStep expected)
    {
        Assert.AreEqual(expected, NightlySelfTestSchedule.Decide(Due, Due.AddDays(-1), block, Due.AddMinutes(minutesLate)));
    }

    [TestMethod]
    public void Decide_OncePerNight()
    {
        Assert.AreEqual(NightlySelfTestStep.None, NightlySelfTestSchedule.Decide(Due, Due, NightlySelfTestBlock.None, Due.AddMinutes(1)));
        Assert.AreEqual(NightlySelfTestStep.None, NightlySelfTestSchedule.Decide(null, null, NightlySelfTestBlock.None, Due));
    }

    [TestMethod]
    public void EveryBlockHasItsOwnReason()
    {
        NightlySelfTestBlock[] blocks = [.. Enum.GetValues<NightlySelfTestBlock>().Where(x => x != NightlySelfTestBlock.None)];

        Assert.AreEqual(blocks.Length, blocks.Select(NightlySelfTestSchedule.Reason).Distinct().Count());
    }
}
