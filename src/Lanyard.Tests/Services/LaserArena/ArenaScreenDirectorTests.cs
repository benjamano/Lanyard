using System.Text.Json;
using Lanyard.Application.Services.LaserArena;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.LaserArena;

[TestClass]
public class ArenaScreenDirectorTests
{
    private static readonly DateTime Start = new(2026, 3, 14, 14, 0, 0, DateTimeKind.Utc);

    private readonly ArenaScreenDirector _director = new();

    private static PlayerScoreDTO Gun(int id, int score, Team? team = Team.Red, string? name = null) =>
        new() { GunId = id, Score = score, Team = team, GunName = name };

    private static LaserGameStatusDTO Status(GameStatus status, int left, params PlayerScoreDTO[] players) => new()
    {
        Status = status,
        TimeRemainingSeconds = left,
        TotalTimeSeconds = 600,
        GameMode = GameMode.FastTeam,
        PlayerScores = [.. players]
    };

    private void Send(double at, GameStatus status, int left, params PlayerScoreDTO[] players) =>
        _director.Apply(Status(status, left, players), Start.AddSeconds(at));

    private ArenaScreenView At(double seconds, ArenaIdleData? idle = null) => _director.View(Start.AddSeconds(seconds), idle ?? ArenaIdleData.Empty);

    // A game that ends at 100 seconds, Red 900 to Green 500.
    private void PlayGame()
    {
        Send(0, GameStatus.InGame, 100, Gun(1, 100), Gun(2, 50, Team.Green));
        Send(98, GameStatus.InGame, 2, Gun(1, 900), Gun(2, 500, Team.Green));
        Send(100, GameStatus.NotStarted, 0, Gun(1, 900), Gun(2, 500, Team.Green));
    }

    [TestMethod]
    public void AGameEnds_WithTheWinner_ThenTheTopThree_ThenEveryonesScores_ThenTheHallOfFame()
    {
        PlayGame();

        Assert.AreEqual(ArenaPhase.Game, At(100.5).Phase, "The last scores are still settling.");
        Assert.AreEqual(ArenaPhase.Winner, At(101).Phase);
        Assert.AreEqual("Red wins", At(101).Result);
        Assert.AreEqual(ArenaPhase.Podium, At(107.5).Phase);
        Assert.AreEqual(ArenaPhase.Scores, At(116).Phase);
        Assert.AreEqual(ArenaPhase.Idle, At(124).Phase);
    }

    private static ArenaIdleData WithCode(double endedAt) => new() { LatestGame = new ArenaSharedGame("image", "14:00", Start.AddSeconds(endedAt)) };

    [TestMethod]
    public void TheCode_FillsTheScreenForAMinute_ThenStaysUntilTheNextGame()
    {
        PlayGame();
        ArenaIdleData idle = WithCode(100);

        Assert.IsNull(At(116, idle).Code, "The final scores come first.");
        Assert.AreEqual(ArenaPhase.Code, At(124, idle).Phase);
        Assert.AreEqual(new ArenaCode("image", "14:00"), At(124, idle).Code);
        Assert.AreEqual("Red wins", At(124, idle).Result);
        Assert.AreEqual(ArenaPhase.Idle, At(184, idle).Phase);
        Assert.IsNotNull(At(3000, idle).Code);

        Send(3001, GameStatus.InGame, 600);
        Assert.IsNull(At(3002, idle).Code);
    }

    [TestMethod]
    public void AGameThatWasNotSaved_ShowsNoCode_RatherThanTheOneBefore()
    {
        PlayGame();
        ArenaIdleData before = WithCode(-500);

        Assert.AreEqual(ArenaPhase.Idle, At(124, before).Phase);
        Assert.IsNull(At(124, before).Code);
    }

    [TestMethod]
    public void AScoreThatArrivesJustAfterTheEnd_StillCounts()
    {
        PlayGame();
        Send(100.4, GameStatus.NotStarted, 0, Gun(1, 900), Gun(2, 950, Team.Green));

        ArenaScreenView winner = At(101);

        Assert.AreEqual("green", winner.Winner);
        Assert.AreEqual("Green wins", winner.Result);
        Assert.AreEqual(ArenaPhase.Podium, At(107.5).Phase, "A late score doesn't restart the ending.");
    }

    [TestMethod]
    public void ANewGame_InterruptsTheLastOnesEnding()
    {
        PlayGame();
        int first = At(103).Game;

        Send(104, GameStatus.GetReady, 0);
        Assert.AreEqual(ArenaPhase.Ready, At(104).Phase);

        Send(106, GameStatus.InGame, 600);
        ArenaScreenView next = At(106);
        Assert.AreEqual(ArenaPhase.Game, next.Phase);
        Assert.AreEqual(first + 1, next.Game);
        Assert.IsEmpty(next.Players);
    }

    [TestMethod]
    public void OpeningTheScreenAfterAGame_ShowsTheHallOfFame_NotAnOldResult()
    {
        Send(0, GameStatus.NotStarted, 0, Gun(1, 900), Gun(2, 500, Team.Green));

        Assert.AreEqual(ArenaPhase.Idle, At(0).Phase);
    }

    [TestMethod]
    public void AGameWithNoScores_HasNoEndingToShow()
    {
        Send(0, GameStatus.InGame, 100);
        Send(20, GameStatus.NotStarted, 0);

        Assert.AreEqual(ArenaPhase.Idle, At(22).Phase);
    }

    [TestMethod]
    public void TheClock_CountsDownBetweenReports_AndScoresDoNotRestartIt()
    {
        Send(0, GameStatus.InGame, 100);
        Assert.AreEqual(97, At(3).Time);

        // A score packet repeats the last time report.
        Send(3.5, GameStatus.InGame, 100, Gun(1, 10));
        Assert.AreEqual(96, At(4).Time);
    }

    [TestMethod]
    public void TheClock_NeverTicksBackwards_ButFollowsARealChange()
    {
        Send(0, GameStatus.InGame, 100);
        Assert.AreEqual(94, At(6).Time);

        Send(6, GameStatus.InGame, 95);
        Assert.AreEqual(94, At(6).Time, "A second out is only the two clocks disagreeing.");
        Assert.AreEqual(93, At(8).Time);

        Send(8, GameStatus.InGame, 300);
        Assert.AreEqual(300, At(8).Time);
    }

    [TestMethod]
    public void TheClock_StartsAgain_WhenTheFirstTimeReportComesAfterTheGameStarts()
    {
        Send(0, GameStatus.InGame, 0);
        Assert.AreEqual(0, At(1).Time);

        Send(3, GameStatus.InGame, 597);
        Assert.AreEqual(597, At(3).Time);
    }

    [TestMethod]
    public void TheClock_ShowsOnceATimeIsReported_EvenWithoutTheGamesLength()
    {
        // The length only comes with the box's settings, which a restarted kiosk hasn't had.
        void SendWithoutLength(double at, GameStatus status, int left)
        {
            LaserGameStatusDTO sent = Status(status, left, Gun(1, 10));
            sent.TotalTimeSeconds = 0;
            _director.Apply(sent, Start.AddSeconds(at));
        }

        SendWithoutLength(0, GameStatus.InGame, 0);
        Assert.IsFalse(At(1).Timed);

        SendWithoutLength(2, GameStatus.InGame, 300);
        Assert.IsTrue(At(3).Timed);
        Assert.AreEqual(299, At(3).Time);
        Assert.AreEqual(0, At(3).Total);
    }

    [TestMethod]
    public void TheGamesLength_IsKept_WhenTheKioskClearsItAtTheEnd()
    {
        Send(0, GameStatus.InGame, 10, Gun(1, 900), Gun(2, 500, Team.Green));
        LaserGameStatusDTO ended = Status(GameStatus.NotStarted, 0, Gun(1, 900), Gun(2, 500, Team.Green));
        ended.TotalTimeSeconds = 0;
        _director.Apply(ended, Start.AddSeconds(10));

        Assert.AreEqual(600, At(10.5).Total);
        Assert.IsTrue(At(10.5).Timed);
    }

    [TestMethod]
    public void ChangingTheModeForTheNextGame_LeavesTheWinnerOfThisOneAlone()
    {
        PlayGame();
        LaserGameStatusDTO changed = Status(GameStatus.NotStarted, 0, Gun(1, 900), Gun(2, 500, Team.Green));
        changed.GameMode = GameMode.StandardSolo;
        changed.ScoresGameMode = GameMode.FastTeam;
        _director.Apply(changed, Start.AddSeconds(102));

        ArenaScreenView winner = At(103);
        Assert.AreEqual(ArenaPhase.Winner, winner.Phase);
        Assert.AreEqual("Red wins", winner.Result);
        Assert.IsFalse(winner.Solo);
        Assert.AreEqual("Fast team", winner.Mode);
    }

    [TestMethod]
    public void AGameWithOneTeamInIt_IsWonByAGun_AsThePastGamesListSays()
    {
        // Kiosks before 1.0.50 send no mode, and the box tags every solo player with the same team.
        LaserGameStatusDTO WithoutMode(GameStatus status, int left)
        {
            LaserGameStatusDTO sent = Status(status, left, Gun(1, 100), Gun(7, 900));
            sent.GameMode = null;
            return sent;
        }

        _director.Apply(WithoutMode(GameStatus.InGame, 10), Start);
        Assert.IsFalse(At(1).Solo, "One team having scored first doesn't make a live game solo.");

        _director.Apply(WithoutMode(GameStatus.NotStarted, 0), Start.AddSeconds(10));

        Assert.IsTrue(At(12).Solo);
        Assert.AreEqual("Gun 7 wins", At(12).Result);
    }

    [TestMethod]
    public void AGameThatStartedWhileTheKioskWasAway_IsANewGame()
    {
        Send(0, GameStatus.InGame, 100, Gun(1, 900));
        int first = At(1).Game;
        _director.Disconnect();

        Send(60, GameStatus.InGame, 40, Gun(1, 950));
        Assert.AreEqual(first, At(60).Game, "The same game, carrying on.");

        _director.Disconnect();
        Send(130, GameStatus.InGame, 580, Gun(2, 10));
        Assert.AreEqual(first + 1, At(130).Game);
        Assert.AreEqual(580, At(130).Time);
    }

    [TestMethod]
    public void AnotherKiosksDirector_CarriesOnTheNumbering()
    {
        Send(0, GameStatus.InGame, 100, Gun(1, 900));
        int first = At(0).Game;

        ArenaScreenDirector other = new(_director);
        other.Apply(Status(GameStatus.InGame, 100, Gun(2, 10)), Start);

        Assert.AreNotEqual(first, other.View(Start, ArenaIdleData.Empty).Game);
    }

    [TestMethod]
    public void ScoresThatStopArriving_AreMarkedOutOfDate_ThenDropped()
    {
        Send(0, GameStatus.InGame, 500, Gun(1, 10));

        Assert.IsFalse(At(14).Stale);
        Assert.IsTrue(At(15).Stale);
        Assert.AreEqual("14:00", At(15).LastUpdate);
        Assert.AreEqual(ArenaPhase.Idle, At(75).Phase);

        Send(80, GameStatus.InGame, 420, Gun(1, 20));
        Assert.AreEqual(ArenaPhase.Game, At(80).Phase, "Back as soon as the kiosk is.");
        Assert.IsFalse(At(80).Stale);
    }

    [TestMethod]
    public void AKioskThatDisconnects_IsOutOfDateStraightAway()
    {
        Send(0, GameStatus.InGame, 500, Gun(1, 10));
        _director.Disconnect();

        Assert.IsTrue(At(1).Stale);
        Assert.HasCount(1, At(1).Players);
    }

    [TestMethod]
    public void EqualScores_ShareAPlace()
    {
        List<ArenaPlayer> ranked = ArenaScreenDirector.Rank([Gun(5, 10), Gun(9, 30), Gun(2, 30, Team.Green), Gun(1, 20)]);

        CollectionAssert.AreEqual(new[] { 2, 9, 1, 5 }, ranked.Select(x => x.Gun).ToArray());
        CollectionAssert.AreEqual(new[] { 1, 1, 3, 4 }, ranked.Select(x => x.Rank).ToArray());
    }

    [TestMethod]
    public void GunsAreCalledByName_WhereTheyHaveOne()
    {
        LaserGameStatusDTO solo = Status(GameStatus.InGame, 100, Gun(4, 50, name: " Viper "), Gun(7, 20));
        solo.GameMode = GameMode.StandardSolo;
        _director.Apply(solo, Start);

        ArenaScreenView view = At(0);

        Assert.IsTrue(view.Solo);
        Assert.AreEqual("Viper wins", view.Result);
        Assert.AreEqual("solo", view.Winner);
        Assert.AreEqual("Gun 7", view.Players[1].Label);
        Assert.IsTrue(view.Players[0].Named);
        Assert.IsFalse(view.Players[1].Named);
    }

    [TestMethod]
    public void LevelScores_AreADraw()
    {
        Send(0, GameStatus.InGame, 100, Gun(1, 50), Gun(2, 50, Team.Green));

        Assert.IsNull(At(0).Winner);
        Assert.AreEqual("Draw", At(0).Result);
    }

    [TestMethod]
    public void AReplay_IsMarkedOnEveryPartOfTheGame()
    {
        LaserGameStatusDTO playing = Status(GameStatus.InGame, 100, Gun(1, 50));
        LaserGameStatusDTO over = Status(GameStatus.NotStarted, 0, Gun(1, 50));
        playing.IsReplay = over.IsReplay = true;
        _director.Apply(playing, Start);
        Assert.IsTrue(At(0).Replay);

        _director.Apply(over, Start.AddSeconds(10));

        foreach (double at in new[] { 10, 11, 17.5, 26 })
        {
            Assert.IsTrue(At(at).Replay, $"at {at}");
        }

        Assert.IsFalse(At(40).Replay, "The Hall of Fame is real.");
    }

    private static readonly ArenaRecord Record = new(900, 1, "Gun 1", false, ["Today", "14:00"], "today 14:00");

    private static readonly ArenaIdleData Full = new()
    {
        Venue = "Play2Day",
        PlayedToday = true,
        TopScores = [Record],
        BestAccuracy = [Record],
        Upcoming = [new ArenaUpcoming(Start.AddSeconds(60), new ArenaNextItem("14:01", "Laser tag", "Room 1"))]
    };

    [TestMethod]
    public void BetweenGames_ThePagesTakeTurns()
    {
        Assert.AreEqual(ArenaIdlePage.Scores, At(0, Full).Idle!.Page);
        Assert.AreEqual(ArenaIdlePage.Accuracy, At(9, Full).Idle!.Page);
        Assert.AreEqual(ArenaIdlePage.Next, At(18, Full).Idle!.Page);
        Assert.AreEqual(ArenaIdlePage.Scores, At(26, Full).Idle!.Page);
    }

    [TestMethod]
    public void APartyThatHasStarted_IsNoLongerNext()
    {
        At(0, Full);

        Assert.IsEmpty(At(60, Full).Idle!.Next);
        Assert.AreNotEqual(ArenaIdlePage.Next, At(72, Full).Idle!.Page);
    }

    [TestMethod]
    public void BeforeTheFirstGameOfTheDay_TheVenueComesFirst()
    {
        ArenaIdleData morning = Full with { PlayedToday = false };

        Assert.AreEqual(ArenaIdlePage.Quiet, At(0, morning).Idle!.Page);
        Assert.AreEqual(ArenaIdlePage.Scores, At(9, morning).Idle!.Page);
    }

    [TestMethod]
    public void WithNothingToShow_ItSaysThereAreNoScores()
    {
        ArenaRecord none = Record with { Value = 0 };

        Assert.AreEqual(ArenaIdlePage.Empty, At(0, new ArenaIdleData { PlayedToday = true, Venue = "Play2Day", BestAccuracy = [none] }).Idle!.Page);
    }

    // laserArena.js reads these names; the browser gets the web defaults for JSON.
    [TestMethod]
    public void TheViewIsSentInTheNamesTheScreenReads()
    {
        string json = JsonSerializer.Serialize(At(0, Full), new JsonSerializerOptions(JsonSerializerDefaults.Web));

        StringAssert.Contains(json, "\"phase\":\"idle\"");
        StringAssert.Contains(json, "\"page\":\"scores\"");
        StringAssert.Contains(json, "\"onBrand\":\"#ffffff\"");
        StringAssert.Contains(json, "\"whenShort\":\"today 14:00\"");
    }
}
