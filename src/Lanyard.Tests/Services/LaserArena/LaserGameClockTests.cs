using Lanyard.Application.Services.LaserArena;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.LaserArena;

// What somebody watching the clock sees, with statuses arriving when a real kiosk's do: the box says
// the time about every 5 seconds, and every score in between repeats that figure.
[TestClass]
public class LaserGameClockTests
{
    private static readonly DateTime Start = new(2026, 3, 14, 14, 0, 0, DateTimeKind.Utc);

    private readonly LaserGameClock _clock = new(ease: true);

    private void Send(double at, int left, GameStatus status = GameStatus.InGame) =>
        _clock.Follow(new LaserGameStatusDTO { Status = status, TimeRemainingSeconds = left, TotalTimeSeconds = 600 }, Start.AddSeconds(at));

    private int At(double seconds) => _clock.Show(Start.AddSeconds(seconds));

    // Plays the updates while looking at the clock ten times a second, and returns each figure with how long it was up.
    private List<(int Figure, double For)> Watch(double until, IEnumerable<(double At, int Left)> updates)
    {
        Queue<(double At, int Left)> waiting = new(updates.OrderBy(x => x.At));
        List<(int Figure, double From)> seen = [];

        for (int tick = 0; tick <= until * 10; tick++)
        {
            double now = tick / 10.0;

            while (waiting.TryPeek(out (double At, int Left) next) && next.At <= now)
            {
                Send(next.At, next.Left);
                waiting.Dequeue();
            }

            int figure = At(now);

            if (seen.Count == 0 || seen[^1].Figure != figure)
            {
                seen.Add((figure, now));
            }
        }

        // The first and last were cut short by the watching, not by the clock.
        return [.. seen.Zip(seen.Skip(1), (a, b) => (a.Figure, b.From - a.From))];
    }

    private static void AssertSteady(List<(int Figure, double For)> seen)
    {
        for (int i = 1; i < seen.Count; i++)
        {
            Assert.AreEqual(seen[i - 1].Figure - 1, seen[i].Figure, "One second at a time.");
            Assert.IsTrue(seen[i].For is > 0.75 and < 1.25, $"{seen[i].Figure} was up for {seen[i].For:0.0} seconds.");
        }
    }

    [TestMethod]
    public void ScoresBetweenTimeReports_DoNotPushTheClockBackUp()
    {
        Send(0, 100);
        Assert.AreEqual(96, At(4.5));

        Send(4.5, 100);

        Assert.AreEqual(96, At(4.5));
        Assert.AreEqual(95, At(5.1));
    }

    [TestMethod]
    public void ABusyGame_DropsOneSecondAtATime()
    {
        // Each time report is up to 1.4 seconds late, and a score lands about every 0.7 seconds.
        double[] late = [0, 0.9, 0.1, 1.4, 0.3, 0, 1.2, 0.6, 0.05, 1.0, 0.2, 1.3];
        List<(double At, int Left)> reports = [.. late.Select((x, i) => (i * 5 + x, 300 - i * 5))];
        IEnumerable<(double At, int Left)> scores = Enumerable.Range(1, 80).Select(i => i * 0.7)
            .Select(at => (at, reports.Last(x => x.At <= at).Left));

        List<(int Figure, double For)> seen = Watch(60, [.. reports, .. scores]);

        Assert.IsGreaterThan(55, seen.Count);
        AssertSteady(seen);
    }

    [TestMethod]
    [DataRow(97, DisplayName = "2 seconds up")]
    [DataRow(93, DisplayName = "2 seconds down")]
    public void AReportThatIsALittleOut_IsEasedIn(int reported)
    {
        List<(int Figure, double For)> seen = Watch(40, [(0, 100), (5, reported)]);

        AssertSteady(seen);
        Assert.AreEqual(reported - 35, At(40.5), "It gets there in the end.");
    }

    [TestMethod]
    [DataRow(300)]
    [DataRow(40)]
    public void ARealChange_ShowsStraightAway(int reported)
    {
        Send(0, 100);
        At(5);
        Send(5, reported);

        Assert.AreEqual(reported, At(5));
        Assert.AreEqual(reported - 3, At(8));
    }

    [TestMethod]
    public void TheFirstTimeOfAGame_ShowsStraightAway()
    {
        Send(0, 0);
        Assert.AreEqual(0, At(1));

        Send(3, 597);
        Assert.AreEqual(597, At(3));
    }

    [TestMethod]
    public void ANewGame_StartsAgain_EvenOnTheFigureTheLastOneStoppedAt()
    {
        Send(0, 600);
        Assert.AreEqual(590, At(10));
        Send(10, 600, GameStatus.NotStarted);
        Send(60, 0, GameStatus.GetReady);

        Send(70, 600);

        Assert.AreEqual(600, At(70));
    }

    [TestMethod]
    public void AMissedGameEnd_IsANewGame_ButAShortDropoutCarriesOn()
    {
        Send(0, 300);
        Send(8, 300);
        Assert.AreEqual(292, At(8), "Back after a few seconds, repeating what it last knew.");

        Send(400, 300);
        Assert.AreEqual(300, At(400));
    }

    [TestMethod]
    public void TheClock_StopsAtZero()
    {
        Send(0, 3);

        Assert.AreEqual(0, At(3));
        Assert.AreEqual(0, At(60));

        Send(61, 2);
        Assert.IsLessThanOrEqualTo(2, At(61));
    }
}
