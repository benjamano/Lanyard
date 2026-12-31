using Lanyard.Application.Services;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Clients;

// The store keeps each kiosk's clock, so a dashboard opened part-way through a game starts from the
// right time and agrees with the ones already open.
[TestClass]
public class LaserGameStatusStoreClockTests
{
    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 3, 14, 14, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static readonly Guid Arena = Guid.NewGuid();

    private readonly ManualTime _time = new();
    private readonly LaserGameStatusStore _store;

    public LaserGameStatusStoreClockTests() => _store = new LaserGameStatusStore(_time);

    private void Wait(double seconds) => _time.Now += TimeSpan.FromSeconds(seconds);

    private void Send(int left, GameStatus status = GameStatus.InGame) =>
        _store.UpdateStatus(Arena, new LaserGameStatusDTO { Status = status, TimeRemainingSeconds = left, TotalTimeSeconds = 600 });

    [TestMethod]
    public void OpenedBetweenTwoReports_StartsFromTheRightTime()
    {
        Send(300);
        Wait(4);
        Send(300);

        Assert.AreEqual(296, _store.GetSecondsLeft(Arena), "Nobody has asked before now.");
    }

    [TestMethod]
    public void ScreensOpenedAtDifferentTimes_ShowTheSame()
    {
        Send(300);
        int[] opened = [0, 7, 13];
        Dictionary<int, List<(DateTimeOffset At, int Left)>> screens = opened.ToDictionary(x => x, _ => new List<(DateTimeOffset, int)>());

        for (int tick = 0; tick <= 300; tick++)
        {
            // A report every 5 seconds, every other one a second late, and scores in between.
            if (tick % 7 == 0)
            {
                int reports = tick / 50;
                Send(300 - (reports % 2 == 1 && tick % 50 < 10 ? reports - 1 : reports) * 5);
            }

            foreach (int screen in opened.Where(x => tick >= x * 10))
            {
                screens[screen].Add((_time.Now, _store.GetSecondsLeft(Arena)));
            }

            Wait(0.1);
        }

        foreach (int screen in opened)
        {
            CollectionAssert.AreEqual(screens[0].Skip(screen * 10).ToList(), screens[screen]);
        }

        Assert.IsTrue(screens[0].Zip(screens[0].Skip(1)).All(x => x.First.Left - x.Second.Left is 0 or 1), "One second at a time.");
    }

    [TestMethod]
    [DataRow(600, DisplayName = "Reset to the figure the last game started on")]
    [DataRow(2, DisplayName = "The figure the last game ended on")]
    public void ANewGameOnTheSameFigure_StartsAgain(int figure)
    {
        Send(figure);
        Wait(20);
        Send(figure, GameStatus.NotStarted);
        Wait(30);

        Send(figure);
        Assert.AreEqual(figure, _store.GetSecondsLeft(Arena));

        Wait(1);
        Assert.AreEqual(figure - 1, _store.GetSecondsLeft(Arena));
    }

    [TestMethod]
    public void AKioskThatDropsOut_CarriesOnFromTheRightTime()
    {
        Send(300);
        Wait(3);
        _store.RemoveStatus(Arena);
        Wait(1);
        Send(300);

        Assert.AreEqual(296, _store.GetSecondsLeft(Arena));
    }

    [TestMethod]
    public void TheStatusItself_KeepsWhatTheBoxSaid()
    {
        Send(300);
        Wait(4);
        Send(300);
        _store.GetSecondsLeft(Arena);

        Assert.IsTrue(_store.TryGetStatus(Arena, out LaserGameStatusDTO? status));
        Assert.AreEqual(300, status!.TimeRemainingSeconds, "Rules and waiting steps decide on this.");
    }

    [TestMethod]
    public void EachKioskHasItsOwnClock()
    {
        Send(300);
        Wait(2);

        Assert.AreEqual(0, _store.GetSecondsLeft(Guid.NewGuid()));
        Assert.AreEqual(298, _store.GetSecondsLeft(Arena));
    }
}
