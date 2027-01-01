using Lanyard.Application.Services.Clients;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Clients;

[TestClass]
public class KioskTimelineBuilderTests
{
    // Winter, so venue time is UTC.
    private static readonly DateTime Noon = new(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Welcome = Guid.NewGuid();
    private static readonly Guid Scores = Guid.NewGuid();

    private readonly List<KioskEvent> _events = [];

    private void At(double minutes, KioskEventKind kind, KioskEventCause? cause = null, int? screen = null, Guid? show = null, int? guns = null, string? from = null, string? to = null) =>
        _events.Add(new KioskEvent
        {
            AtUtc = Noon.AddMinutes(minutes), Kind = kind, Cause = cause, DisplayIndex = screen, ShowId = show, GunCount = guns, FromVersion = from, ToVersion = to
        });

    private List<KioskTimelineEntry> Build(double nowMinutes = 600) => KioskTimelineBuilder.Build(
        [.. _events.OrderBy(x => x.AtUtc)], new Dictionary<Guid, string> { [Welcome] = "Party welcome", [Scores] = "Scores" }, Noon.AddMinutes(nowMinutes));

    private static void Is(KioskTimelineEntry entry, KioskTimelineKind kind, string what, string? detail, bool problem)
    {
        Assert.AreEqual((kind, what, detail, problem), (entry.Kind, entry.What, entry.Detail, entry.IsProblem));
    }

    [TestMethod]
    public void ACrash_IsOneLine_NotARestartAndAnOutage()
    {
        At(0, KioskEventKind.Disconnected);
        At(0.1, KioskEventKind.AppRestarted, KioskEventCause.Unexpected);
        At(20 / 60d, KioskEventKind.Connected);

        KioskTimelineEntry only = Build().Single();
        Is(only, KioskTimelineKind.AppCrashed, "App stopped unexpectedly and restarted", "Back after 20 seconds", true);
        Assert.AreEqual((Noon, Noon.AddSeconds(20)), (only.AtUtc, only.UntilUtc));
    }

    [TestMethod]
    [DataRow(KioskEventKind.AppRestarted, KioskEventCause.Requested, "App restarted from Lanyard", false)]
    [DataRow(KioskEventKind.AppRestarted, KioskEventCause.Closed, "App restarted", false)]
    [DataRow(KioskEventKind.AppRestarted, null, "App restarted", false)]
    [DataRow(KioskEventKind.PcRestarted, KioskEventCause.Scheduled, "PC restarted on schedule", false)]
    [DataRow(KioskEventKind.PcRestarted, KioskEventCause.Requested, "PC restarted from Lanyard", false)]
    [DataRow(KioskEventKind.PcRestarted, null, "PC restarted", true)]
    public void ARestart_SaysWhy(KioskEventKind kind, KioskEventCause? cause, string what, bool problem)
    {
        At(0, KioskEventKind.Disconnected);
        At(1, kind, cause);
        At(2, KioskEventKind.Connected);

        KioskTimelineEntry only = Build().Single();
        Assert.AreEqual((what, problem), (only.What, only.IsProblem));
    }

    [TestMethod]
    public void CuesThatFailTogether_AreOneLine()
    {
        At(0, KioskEventKind.CueFailed, screen: 0, show: Welcome);
        At(60, KioskEventKind.CueFailed, screen: 0, show: Welcome);
        At(60.01, KioskEventKind.CueFailed, screen: 0, show: Welcome);

        KioskTimelineEntry[] lines = [.. Build().OrderBy(x => x.AtUtc)];
        Assert.AreEqual(2, lines.Length);
        Is(lines[0], KioskTimelineKind.Cue, "A cue in “Party welcome” didn't run", null, true);
        Is(lines[1], KioskTimelineKind.Cue, "2 cues in “Party welcome” didn't run", null, true);
    }

    [TestMethod]
    public void TwoRestartsCloseTogether_AreTwoLines()
    {
        At(0, KioskEventKind.Disconnected);
        At(0.1, KioskEventKind.AppRestarted, KioskEventCause.Unexpected);
        At(0.2, KioskEventKind.Connected);
        At(0.8, KioskEventKind.Disconnected);
        At(0.9, KioskEventKind.AppRestarted, KioskEventCause.Requested);
        At(1, KioskEventKind.Connected);

        CollectionAssert.AreEqual(new[] { "App stopped unexpectedly and restarted", "App restarted from Lanyard" }, Build().Select(x => x.What).ToArray());
    }

    [TestMethod]
    public void AKioskThatNeverCameBackFromLanyardRestarting_IsOffline()
    {
        At(0, KioskEventKind.Disconnected, KioskEventCause.ServerRestarted);

        Assert.AreEqual(KioskTimelineKind.ServerRestarted, Build(nowMinutes: 2).Single().Kind);
        Is(Build(nowMinutes: 60).Single(), KioskTimelineKind.Offline, "Went offline", "Not back yet", true);
    }

    [TestMethod]
    public void AnUpdate_IsOneLine_WithItsRestarts()
    {
        At(0, KioskEventKind.Disconnected);
        At(0.2, KioskEventKind.AppRestarted, KioskEventCause.Update);
        At(0.5, KioskEventKind.Connected);
        At(0.5, KioskEventKind.VersionChanged, from: "1.0.56", to: "1.0.57");

        Is(Build().Single(), KioskTimelineKind.VersionChanged, "Updated from 1.0.56 to 1.0.57", "Back after 30 seconds", false);
    }

    [TestMethod]
    public void AnOlderVersion_IsMovedBackTo()
    {
        At(0, KioskEventKind.VersionChanged, from: "1.0.10", to: "1.0.9");

        Is(Build().Single(), KioskTimelineKind.VersionChanged, "Moved back from 1.0.10 to 1.0.9", null, false);
    }

    [TestMethod]
    public void ALongOutage_IsShownAsWellAsTheRestartThatEndedIt()
    {
        At(0, KioskEventKind.Disconnected);
        At(899, KioskEventKind.PcRestarted);
        At(900, KioskEventKind.Connected);

        List<KioskTimelineEntry> entries = Build(1000);
        Assert.HasCount(2, entries);
        Is(entries[0], KioskTimelineKind.Offline, "Went offline", "Back at 03:00 on Mon 28 Dec, after 15 hours", true);
        Is(entries[1], KioskTimelineKind.PcRestarted, "PC restarted", null, true);
    }

    [TestMethod]
    public void AKioskThatHasntComeBack_SaysSo()
    {
        At(0, KioskEventKind.Connected);
        At(10, KioskEventKind.Disconnected);

        KioskTimelineEntry only = Build().Single();
        Is(only, KioskTimelineKind.Offline, "Went offline", "Not back yet", true);
        Assert.IsNull(only.UntilUtc);
    }

    [TestMethod]
    public void TheServerRestarting_IsNotTheKiosksProblem()
    {
        // The goodbye may or may not have been saved as the server stopped.
        At(0, KioskEventKind.Connected);
        At(10, KioskEventKind.Connected, KioskEventCause.ServerRestarted);
        At(60, KioskEventKind.Disconnected, KioskEventCause.ServerRestarted);
        At(61, KioskEventKind.Connected, KioskEventCause.ServerRestarted);

        List<KioskTimelineEntry> entries = Build();
        Assert.HasCount(2, entries);
        Assert.IsTrue(entries.All(x => x is { Kind: KioskTimelineKind.ServerRestarted, What: "Lanyard restarted", IsProblem: false }));
    }

    [TestMethod]
    public void AKioskAlreadyOffline_WhenTheServerRestarted_WasStillOffline()
    {
        At(0, KioskEventKind.Disconnected);
        At(30, KioskEventKind.Connected, KioskEventCause.ServerRestarted);

        Is(Build().Single(), KioskTimelineKind.Offline, "Went offline", "Back at 12:30, after 30 minutes", true);
    }

    [TestMethod]
    public void AConnectionReplacedBeforeTheOldOneWasMissed_IsAReconnection()
    {
        At(0, KioskEventKind.Connected);
        At(5, KioskEventKind.Connected);

        Is(Build().Single(), KioskTimelineKind.Reconnected, "Reconnected", "Its connection dropped for a moment", false);
    }

    [TestMethod]
    public void CameraDropsCloseTogether_AreOneLine()
    {
        for (int i = 0; i < 6; i++)
        {
            At(i * 3, KioskEventKind.CameraLost);
            At(i * 3 + 0.1, KioskEventKind.CameraBack);
        }

        At(120, KioskEventKind.CameraLost);
        At(120.1, KioskEventKind.CameraBack);
        At(300, KioskEventKind.CameraLost);

        List<KioskTimelineEntry> entries = Build();
        Assert.HasCount(3, entries);
        Is(entries[0], KioskTimelineKind.Camera, "Camera dropped 6 times", "Steady again from 12:15", true);
        Is(entries[1], KioskTimelineKind.Camera, "Camera dropped", "Back after 6 seconds", true);
        Is(entries[2], KioskTimelineKind.Camera, "Camera dropped", "No picture since", true);
    }

    [TestMethod]
    public void ACameraStillDeadAfterItsKioskCameBack_IsAProblemOfItsOwn()
    {
        At(0, KioskEventKind.Disconnected);
        At(0.1, KioskEventKind.CameraLost);
        At(1, KioskEventKind.Connected);
        At(2, KioskEventKind.CameraLost);

        KioskTimelineEntry camera = Build().Single(x => x.Kind == KioskTimelineKind.Camera);
        Is(camera, KioskTimelineKind.Camera, "Camera dropped", "No picture since", true);
        Assert.AreEqual(Noon.AddMinutes(2), camera.AtUtc);
    }

    [TestMethod]
    public void TheSameLostCameraNotedTwice_IsOneDrop()
    {
        At(0, KioskEventKind.Connected);
        At(1, KioskEventKind.CameraLost);
        At(5, KioskEventKind.Connected);
        At(6, KioskEventKind.CameraLost);
        At(7, KioskEventKind.CameraBack);
        At(200, KioskEventKind.CameraBack);

        Is(Build().Single(x => x.Kind == KioskTimelineKind.Camera), KioskTimelineKind.Camera, "Camera dropped", "Back after 6 minutes", true);
    }

    [TestMethod]
    public void TheCameraOfAKioskThatIsAway_IsNotASecondProblem()
    {
        At(0, KioskEventKind.CameraLost);
        At(0.5, KioskEventKind.Disconnected);
        At(5, KioskEventKind.Connected);
        At(6, KioskEventKind.CameraBack);

        Assert.AreEqual(KioskTimelineKind.Offline, Build().Single().Kind);
    }

    [TestMethod]
    public void OnlyRealScreenChanges_AreShown()
    {
        At(0, KioskEventKind.ScreenStarted, screen: 0, show: Welcome);
        At(0, KioskEventKind.ScreenStarted, screen: 1, show: Scores);

        // The page reloads.
        At(10, KioskEventKind.ScreenStopped, screen: 0, show: Welcome);
        At(10.1, KioskEventKind.ScreenStarted, screen: 0, show: Welcome);

        // Replaced: the old show stops just after the new one starts.
        At(20, KioskEventKind.ScreenStarted, screen: 0, show: Scores);
        At(20.01, KioskEventKind.ScreenStopped, screen: 0, show: Welcome);

        // The kiosk goes away for a while, and its show with it.
        At(30, KioskEventKind.Disconnected);
        At(31, KioskEventKind.ScreenStopped, screen: 0, show: Scores);
        At(45, KioskEventKind.Connected);
        At(46, KioskEventKind.ScreenStarted, screen: 0, show: Scores);

        At(60, KioskEventKind.ScreenStopped, screen: 0, show: Scores);
        At(70, KioskEventKind.ScreenStarted, screen: 1, show: Guid.NewGuid());

        CollectionAssert.AreEqual(
            new[]
            {
                "Screen 1 changed to “Party welcome”", "Screen 2 changed to “Scores”", "Screen 1 changed to “Scores”",
                "Screen 1 stopped showing “Scores”", "Screen 2 changed to a show that has been deleted"
            },
            Build().Where(x => x.Kind == KioskTimelineKind.Screen).Select(x => x.What).ToArray());
    }

    [TestMethod]
    public void LaserGames_HaveALengthAndGuns()
    {
        At(0, KioskEventKind.GameEnded, guns: 1);
        At(10, KioskEventKind.GameStarted);
        At(25, KioskEventKind.GameEnded, guns: 14);
        At(40, KioskEventKind.GameStarted);
        At(80, KioskEventKind.GameStarted);

        List<KioskTimelineEntry> entries = Build(nowMinutes: 90);
        CollectionAssert.AreEqual(new[] { true, false, false, false }, entries.Select(x => x.OnlyEndSeen).ToArray());
        CollectionAssert.AreEqual(
            new[] { "1 gun. The kiosk wasn't connected when it started", "15 minutes, 14 guns", "Its end wasn't seen", "Still playing" },
            entries.Select(x => x.Detail).ToArray());
        Assert.IsFalse(entries.Any(x => x.IsProblem));
    }

    [TestMethod]
    public void TwoGamesEitherSideOfAnOutage_AreNotOneLongGame()
    {
        At(0, KioskEventKind.GameStarted);
        At(5, KioskEventKind.Disconnected);
        At(45, KioskEventKind.Connected);
        At(50, KioskEventKind.GameEnded, guns: 8);
        At(100, KioskEventKind.GameStarted);
        At(300, KioskEventKind.GameEnded, guns: 9);

        CollectionAssert.AreEqual(
            new[] { "Its end wasn't seen", "8 guns. The kiosk wasn't connected when it started", "Its end wasn't seen", "9 guns. The kiosk wasn't connected when it started" },
            Build().Where(x => x.Kind == KioskTimelineKind.LaserGame).Select(x => x.Detail).ToArray());
    }

    [TestMethod]
    public void ARestart_IsWorkedOutFromTheReportsEitherSide()
    {
        ClientHealthSnapshot last = new() { LastHeartbeatUtc = Noon, ProcessStartedUtc = Noon.AddHours(-5), MachineUptimeSeconds = 20000 };
        DateTime now = Noon.AddMinutes(2);

        KioskHealthReportDTO Report(DateTime started, long uptime, KioskLastExit? exit = null) => new() { ProcessStartedUtc = started, MachineUptimeSeconds = uptime, LastExit = exit };

        Assert.IsNull(KioskRestart.Find(last, Report(last.ProcessStartedUtc.AddTicks(7), 20120), now), "The database rounds the time.");

        Assert.AreEqual(new KioskRestart(Noon.AddMinutes(1), false, KioskEventCause.Unexpected),
            KioskRestart.Find(last, Report(Noon.AddMinutes(1), 20120, KioskLastExit.Unexpected), now));
        Assert.AreEqual(new KioskRestart(Noon.AddMinutes(1), false, null),
            KioskRestart.Find(last, Report(Noon.AddMinutes(1), 20120), now), "An older kiosk can't say why.");

        // Windows doesn't let the app leave a note, so an app that "stopped unexpectedly" says nothing about the PC.
        Assert.AreEqual(new KioskRestart(Noon.AddMinutes(1), true, null),
            KioskRestart.Find(last, Report(Noon.AddMinutes(1), 60, KioskLastExit.Unexpected), now));
        Assert.AreEqual(new KioskRestart(Noon.AddMinutes(1), true, KioskEventCause.Requested),
            KioskRestart.Find(last, Report(Noon.AddMinutes(1), 60, KioskLastExit.Requested), now));

        Assert.AreEqual(now, KioskRestart.Find(last, Report(Noon.AddDays(30), 20120), now)!.AtUtc, "The kiosk's clock is wrong.");
    }
}
