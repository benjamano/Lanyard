using System.Text;
using Lanyard.App.Components.Clients.History;
using Lanyard.Application.Services.Clients;
using Lanyard.Shared.DTO;
using Lanyard.Shared.LaserGame;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Components.Clients;

[TestClass]
public class KioskHistoryDisplayTests
{
    private static readonly DateOnly Day = new(2026, 12, 20);
    private static readonly DateTime Midnight = new(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);

    private static KioskTimelineEntry Entry(KioskTimelineKind kind, double fromHour, double? untilHour = null, bool problem = false) =>
        new(At(fromHour), untilHour is double until ? At(until) : null, kind, "What", null, problem);

    private static DateTime At(double hour) => Midnight.AddMinutes(Math.Round(hour * 60));

    private static List<KioskDayBar> Bars(DateTime? now = null, DateTime? keptSince = null, params KioskTimelineEntry[] entries) =>
        KioskHistoryDisplay.Bars(entries, Day, keptSince ?? Midnight.AddDays(-5), now ?? Midnight.AddDays(3));

    [TestMethod]
    public void TheStrip_ShowsWhenItWasOfflineAndPlaying()
    {
        List<KioskDayBar> bars = Bars(entries: [Entry(KioskTimelineKind.Offline, 6, 12), Entry(KioskTimelineKind.LaserGame, 18, 19.2), Entry(KioskTimelineKind.AppCrashed, 21, 21.6)]);

        CollectionAssert.AreEqual(
            new[] { new KioskDayBar(25, 25, "off"), new KioskDayBar(75, 5, "game"), new KioskDayBar(87.5, 2.5, "off") },
            bars.Select(x => x with { Left = Math.Round(x.Left, 3), Width = Math.Round(x.Width, 3) }).ToArray());
    }

    [TestMethod]
    public void TheStrip_CutsOffWhatRunsPastTheDay()
    {
        KioskDayBar bar = Bars(entries: [Entry(KioskTimelineKind.Offline, -30, 60)]).Single();

        Assert.AreEqual(new KioskDayBar(0, 100, "off"), bar);
    }

    [TestMethod]
    public void StillOffline_RunsUpToNow_AndTheRestOfTodayIsBlank()
    {
        List<KioskDayBar> bars = Bars(now: Midnight.AddHours(12), entries: [Entry(KioskTimelineKind.Offline, 6)]);

        CollectionAssert.AreEqual(new[] { new KioskDayBar(25, 25, "off"), new KioskDayBar(50, 50, "none") }, bars);
    }

    [TestMethod]
    public void BeforeAnythingWasRecorded_IsBlank()
    {
        CollectionAssert.AreEqual(new[] { new KioskDayBar(0, 50, "none") }, Bars(keptSince: Midnight.AddHours(12)));
    }

    [TestMethod]
    public void WithNothingEverRecorded_TheWholeDayIsBlank_NotOnline()
    {
        KioskTimelineEntry alert = Entry(KioskTimelineKind.Alert, 6, problem: true);

        CollectionAssert.AreEqual(new[] { new KioskDayBar(0, 100, "none") }, KioskHistoryDisplay.Bars([alert], Day, null, Midnight.AddDays(3)));
        Assert.AreEqual(100, KioskHistoryDisplay.Bars([alert], Day, null, Midnight.AddHours(12)).Where(x => x.Kind == "none").Sum(x => x.Width));
    }

    // The clocks go back at 02:00 on 25 October 2026, so 01:00 to 02:00 happens twice.
    private static readonly DateOnly Autumn = new(2026, 10, 25);
    private static readonly DateTime TenToTwoTheFirstTime = new(2026, 10, 25, 0, 50, 0, DateTimeKind.Utc);

    [TestMethod]
    public void WhenTheClocksGoBack_SomethingThatEndsEarlierByTheClock_IsStillShown()
    {
        KioskTimelineEntry entry = new(TenToTwoTheFirstTime, TenToTwoTheFirstTime.AddMinutes(20), KioskTimelineKind.Offline, "What", null, true);

        KioskDayBar bar = KioskHistoryDisplay.Bars([entry], Autumn, TenToTwoTheFirstTime.AddDays(-5), TenToTwoTheFirstTime.AddDays(5)).Single();
        Assert.AreEqual("off", bar.Kind);
        Assert.IsTrue(bar.Width > 0);
    }

    [TestMethod]
    public void WhenTheClocksGoBack_TheLogForSomething_CoversAllOfIt()
    {
        KioskTimelineEntry entry = new(TenToTwoTheFirstTime, TenToTwoTheFirstTime.AddMinutes(20), KioskTimelineKind.Offline, "What", null, true);

        (DateTime from, DateTime to) = KioskHistoryDisplay.Covers(KioskHistoryDisplay.LogAround(entry, Autumn));
        Assert.IsTrue(from <= entry.AtUtc.AddMinutes(-5) && to >= entry.UntilUtc!.Value.AddMinutes(5), $"{from:O} to {to:O}");
    }

    [TestMethod]
    public void ALogPeriod_CoversItsLastMinute_AndTheWholeDayWithoutTimes()
    {
        Assert.AreEqual((At(10), At(10.5).AddMinutes(1).AddTicks(-1)), KioskHistoryDisplay.Covers(new KioskLogPeriod(Day, new TimeOnly(10, 0), new TimeOnly(10, 30))));
        Assert.AreEqual((Midnight, Midnight.AddDays(1).AddTicks(-1)), KioskHistoryDisplay.Covers(new KioskLogPeriod(Day)));

        (DateTime from, DateTime to) = KioskHistoryDisplay.Covers(new KioskLogPeriod(Day, new TimeOnly(15, 0), new TimeOnly(14, 0)));
        Assert.IsTrue(from > to, "A backwards period has to be recognised as one.");
    }

    [TestMethod]
    public void AGameOnTheTimeline_OpensTheRecordingThatStartedThen()
    {
        RecordedLaserGameDTO before = Recording("before", 13.5, 13.95), it = Recording("it", 14.02, 14.25), next = Recording("next", 14.3, null);

        Assert.AreSame(it, KioskHistoryDisplay.RecordingOf(Entry(KioskTimelineKind.LaserGame, 14, 14.25), [next, it, before]));
        Assert.IsNull(KioskHistoryDisplay.RecordingOf(Entry(KioskTimelineKind.LaserGame, 16), [next, it, before]));
    }

    [TestMethod]
    public void AGameNobodySawStart_OpensTheRecordingThatEndedThen_NotTheNextGame()
    {
        RecordedLaserGameDTO it = Recording("it", 14, 14.25), next = Recording("next", 14.27, 14.5);
        KioskTimelineEntry ended = Entry(KioskTimelineKind.LaserGame, 14.25) with { OnlyEndSeen = true };

        Assert.AreSame(it, KioskHistoryDisplay.RecordingOf(ended, [next, it]));

        // The kiosk is asked by when a game started.
        (DateTime from, DateTime to) = KioskHistoryDisplay.MayHaveStarted(ended);
        Assert.IsTrue(from <= it.StartedUtc && to >= it.StartedUtc);
    }

    private static RecordedLaserGameDTO Recording(string id, double fromHour, double? untilHour) =>
        new() { Id = id, StartedUtc = At(fromHour), EndedUtc = untilHour is double until ? At(until) : null };

    [TestMethod]
    public void OnlyWhatTookTheKioskAway_IsOffline()
    {
        Assert.AreEqual(0, Bars(entries: [Entry(KioskTimelineKind.Camera, 3, 4, true), Entry(KioskTimelineKind.AppRestarted, 5), Entry(KioskTimelineKind.Alert, 6)]).Count);
    }

    [TestMethod]
    public void TheStrip_GoesByTheClock_WhenTheClocksChange()
    {
        // 29 March 2026 has 23 hours. Midday there is 11:00 UTC.
        DateOnly spring = new(2026, 3, 29);
        DateTime midday = new(2026, 3, 29, 11, 0, 0, DateTimeKind.Utc);
        KioskTimelineEntry entry = new(midday, midday.AddHours(6), KioskTimelineKind.Offline, "What", null, true);

        Assert.AreEqual(new KioskDayBar(50, 25, "off"), KioskHistoryDisplay.Bars([entry], spring, midday.AddDays(-5), midday.AddDays(5)).Single());
    }

    [TestMethod]
    public void ALineFromAnEarlierDay_ShowsItsDate()
    {
        Assert.AreEqual("06:30", KioskHistoryDisplay.Time(Entry(KioskTimelineKind.Offline, 6.5), Day));
        Assert.AreEqual("19 Dec", KioskHistoryDisplay.Time(Entry(KioskTimelineKind.Offline, -2), Day));
    }

    [TestMethod]
    public void TheLogForSomething_IsFiveMinutesEitherSide_AndStaysInTheDay()
    {
        Assert.AreEqual(new KioskLogPeriod(Day, new TimeOnly(5, 55), new TimeOnly(6, 35)), KioskHistoryDisplay.LogAround(Entry(KioskTimelineKind.Offline, 6, 6.5), Day));
        Assert.AreEqual(new KioskLogPeriod(Day, new TimeOnly(5, 55), new TimeOnly(6, 5)), KioskHistoryDisplay.LogAround(Entry(KioskTimelineKind.Alert, 6), Day));

        // The start of a long absence says why it began.
        Assert.AreEqual(new KioskLogPeriod(Day, new TimeOnly(5, 55), new TimeOnly(7, 0)), KioskHistoryDisplay.LogAround(Entry(KioskTimelineKind.Offline, 6, 20), Day));

        Assert.AreEqual(new KioskLogPeriod(Day, new TimeOnly(0, 0), new TimeOnly(0, 7)), KioskHistoryDisplay.LogAround(Entry(KioskTimelineKind.Alert, 2 / 60d), Day));
        Assert.AreEqual(new KioskLogPeriod(Day, new TimeOnly(23, 53), new TimeOnly(23, 59)), KioskHistoryDisplay.LogAround(Entry(KioskTimelineKind.Alert, 23 + 58 / 60d), Day));

        // One that began the day before opens on that day.
        Assert.AreEqual(Day.AddDays(-1), KioskHistoryDisplay.LogAround(Entry(KioskTimelineKind.Offline, -2, 5), Day).Day);
    }

    [TestMethod]
    [DataRow("4,@015,0", "Game status", "In game")]
    [DataRow("5,11,1,2,0,0,0,0", "Hit", "Gun 11, by gun 1")]
    [DataRow("3,1,0,30,1,30,3,10,0", "Player score", "Gun 1, red: 30 points, 10% accuracy")]
    [DataRow("1,7573,\"@002\",900,1", "Time left", "900 seconds, Standard team")]
    public void APacket_IsSaidInWords(string packet, string kind, string says)
    {
        LaserPacketDescription means = LaserPacketDescriber.Describe(Encoding.ASCII.GetBytes(packet));

        Assert.IsTrue(means.Recognised, "The example should be one Lanyard understands.");
        Assert.AreEqual(kind, means.Kind);
        Assert.AreEqual(says, KioskHistoryDisplay.Says(means));
    }

    [TestMethod]
    public void AnUnrecognisedPacket_SaysNothing()
    {
        Assert.IsNull(KioskHistoryDisplay.Says(LaserPacketDescriber.Describe("8,2,xxxx,14"u8)));
    }

    [TestMethod]
    [DataRow(0, "0:00")]
    [DataRow(9_400, "0:09")]
    [DataRow(905_000, "15:05")]
    [DataRow(-12_000, "-0:12")]
    [DataRow(-400, "0:00")]
    public void APacketsTime_IsFromTheStartOfTheGame(long offsetMs, string time) => Assert.AreEqual(time, KioskHistoryDisplay.Offset(offsetMs));

    [TestMethod]
    [DataRow("1.0.56", true)]
    [DataRow("1.0.57", false)]
    [DataRow("1.1.0", false)]
    [DataRow(null, false)]
    public void OnlyAKioskKnownToBeOld_IsAskedToUpdate(string? version, bool needsUpdate) => Assert.AreEqual(needsUpdate, KioskHistoryDisplay.NeedsUpdate(version));
}
