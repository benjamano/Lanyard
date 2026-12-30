using Lanyard.Application.Services;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Dashboards;

// Which laser status packets are worth redrawing a dashboard for: only those that change whether a
// kiosk named in a "Show only when…" condition is in a game.
[TestClass]
public class WidgetGameWatchTests
{
    private static readonly Guid Arena = Guid.NewGuid();
    private static readonly Guid SecondArena = Guid.NewGuid();

    private readonly LaserGameStatusStore _store = new();

    private static DashboardWidget Widget(params AutomationRuleCondition[] conditions) => new TextAreaWidget
    {
        ShowConditionsJson = WidgetShowConditions.Serialize(conditions.Select((c, i) => { c.SortOrder = i; c.IsActive = true; return c; }))
    };

    private static AutomationRuleCondition Game(Guid kiosk, bool inGame) => new()
    {
        ConditionType = AutomationConditionType.ClientGameStatus,
        ParametersJson = AutomationConditionParameters.Serialize(new ClientGameStatusConditionParameters(kiosk, inGame))
    };

    private static AutomationRuleCondition Evening() => new()
    {
        ConditionType = AutomationConditionType.TimeWindow,
        ParametersJson = AutomationConditionParameters.Serialize(new TimeWindowConditionParameters(new TimeOnly(18, 0), new TimeOnly(23, 0)))
    };

    private WidgetGameWatch Watching(params DashboardWidget[] widgets)
    {
        WidgetGameWatch watch = new(_store);
        watch.Follow(widgets);
        return watch;
    }

    // A packet as the grid hears of it: the store has already taken it.
    private bool Packet(WidgetGameWatch watch, Guid kiosk, GameStatus status, int secondsLeft = 600)
    {
        _store.UpdateStatus(kiosk, new LaserGameStatusDTO { Status = status, TimeRemainingSeconds = secondsLeft });
        return watch.HasFlipped(kiosk);
    }

    [TestMethod]
    public void NoGameCondition_NoPacketMatters()
    {
        WidgetGameWatch watch = Watching(new TextAreaWidget(), Widget(Evening()));

        Assert.IsFalse(Packet(watch, Arena, GameStatus.NotStarted));
        Assert.IsFalse(Packet(watch, Arena, GameStatus.InGame));
    }

    [TestMethod]
    public void OnlyTheStartAndTheEndOfAGameMatter()
    {
        WidgetGameWatch watch = Watching(Widget(Game(Arena, true)));
        Packet(watch, Arena, GameStatus.NotStarted);

        Assert.IsFalse(Packet(watch, Arena, GameStatus.GetReady), "Getting ready isn't in a game.");
        Assert.IsTrue(Packet(watch, Arena, GameStatus.InGame));

        for (int left = 599; left > 580; left--)
        {
            Assert.IsFalse(Packet(watch, Arena, GameStatus.InGame, left));
        }

        Assert.IsTrue(Packet(watch, Arena, GameStatus.NotStarted));
        Assert.IsFalse(Packet(watch, Arena, GameStatus.NotStarted));
    }

    [TestMethod]
    public void TheFirstPacketAlwaysMatters()
    {
        // It may have changed between the dashboard being drawn and starting to listen.
        _store.UpdateStatus(Arena, new LaserGameStatusDTO { Status = GameStatus.InGame });
        WidgetGameWatch watch = Watching(Widget(Game(Arena, true)));

        Assert.IsTrue(Packet(watch, Arena, GameStatus.InGame));
        Assert.IsFalse(Packet(watch, Arena, GameStatus.InGame));
    }

    [TestMethod]
    public void AKioskNoConditionNames_DoesNotMatter()
    {
        WidgetGameWatch watch = Watching(Widget(Game(Arena, true)));

        Assert.IsFalse(Packet(watch, SecondArena, GameStatus.InGame));
        Assert.IsFalse(Packet(watch, SecondArena, GameStatus.NotStarted));
    }

    [TestMethod]
    public void EachKioskIsFollowedByItself()
    {
        WidgetGameWatch watch = Watching(Widget(Evening(), Game(Arena, true)), Widget(Game(SecondArena, false)));
        Packet(watch, Arena, GameStatus.InGame);
        Packet(watch, SecondArena, GameStatus.NotStarted);

        Assert.IsTrue(Packet(watch, SecondArena, GameStatus.InGame));
        Assert.IsFalse(Packet(watch, Arena, GameStatus.InGame));
        Assert.IsTrue(Packet(watch, Arena, GameStatus.NotStarted));
    }

    [TestMethod]
    public void AKioskDroppingOutMidGame_Matters_AndSoDoesItComingBack()
    {
        WidgetGameWatch watch = Watching(Widget(Game(Arena, true)));
        Packet(watch, Arena, GameStatus.InGame);

        _store.RemoveStatus(Arena);
        Assert.IsTrue(watch.HasFlipped(Arena));

        Assert.IsTrue(Packet(watch, Arena, GameStatus.InGame));
    }

    [TestMethod]
    public void AKioskDroppingOutBetweenGames_DoesNot()
    {
        WidgetGameWatch watch = Watching(Widget(Game(Arena, true)));
        Packet(watch, Arena, GameStatus.NotStarted);

        _store.RemoveStatus(Arena);

        Assert.IsFalse(watch.HasFlipped(Arena));
    }

    [TestMethod]
    public void AskedAboutAllOfThem_ItKnowsEachOneFromThenOn()
    {
        WidgetGameWatch watch = Watching(Widget(Game(Arena, true)), Widget(Game(SecondArena, true)));

        Assert.IsTrue(watch.AnyFlipped(), "Neither has been asked about yet.");
        Assert.IsFalse(watch.AnyFlipped());
        Assert.IsFalse(Packet(watch, Arena, GameStatus.NotStarted));

        _store.UpdateStatus(SecondArena, new LaserGameStatusDTO { Status = GameStatus.InGame });
        Assert.IsTrue(watch.AnyFlipped());
        Assert.IsFalse(Watching(new TextAreaWidget()).AnyFlipped(), "No kiosk to ask about.");
    }

    [TestMethod]
    public void FollowingAgain_KeepsWhatItKnows_AndTakesOnNewKiosks()
    {
        WidgetGameWatch watch = Watching(Widget(Game(Arena, true)));
        Packet(watch, Arena, GameStatus.InGame);

        watch.Follow([Widget(Game(Arena, false)), Widget(Game(SecondArena, true))]);

        Assert.IsFalse(Packet(watch, Arena, GameStatus.InGame), "The same kiosk, still in the same game.");
        Assert.IsTrue(Packet(watch, SecondArena, GameStatus.InGame));

        watch.Follow([Widget(Game(SecondArena, true))]);

        Assert.IsFalse(Packet(watch, Arena, GameStatus.NotStarted), "Nothing names it any more.");
    }

    [TestMethod]
    public void UnreadableConditions_AreLeftOut()
    {
        AutomationRuleCondition broken = new() { ConditionType = AutomationConditionType.ClientGameStatus, ParametersJson = "{}" };
        WidgetGameWatch watch = Watching(new TextAreaWidget { ShowConditionsJson = "{not json" }, Widget(broken), Widget(Game(Arena, true)));

        Assert.IsTrue(Packet(watch, Arena, GameStatus.InGame));
        Assert.IsFalse(Packet(watch, Guid.Empty, GameStatus.InGame));
    }
}
