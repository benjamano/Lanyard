using Lanyard.Application.Services;
using Lanyard.Application.Services.Clients;
using Lanyard.Infrastructure.DTO;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Tests.Services.LaserGuns;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Clients;

/// <summary>
/// A replayed game must never be recorded, and must only reach automation when an Admin asked for
/// it, logged as a test. A real game, before or after a replay, behaves exactly as before.
/// </summary>
[TestClass]
public class LaserGameStatusIngestServiceTests
{
    private static readonly AutomationRunTag Tag = new("admin-1", "Sam Admin");

    private Guid _clientId;
    private Guid _gameId;
    private LaserGameStatusStore _statusStore = null!;
    private PacketCaptureStore _captureStore = null!;
    private Mock<IAutomationEngineService> _engine = null!;
    private Mock<IGameResultService> _results = null!;
    private Mock<IKioskEventLog> _events = null!;
    private LaserGameStatusIngestService _ingest = null!;

    private readonly List<(GameStatus Status, AutomationRunTag? Tag)> _transitions = [];

    [TestInitialize]
    public void SetUp()
    {
        _clientId = Guid.NewGuid();
        _gameId = Guid.NewGuid();
        _statusStore = new LaserGameStatusStore();
        _captureStore = new PacketCaptureStore(TimeProvider.System);
        _engine = new Mock<IAutomationEngineService>();
        _results = new Mock<IGameResultService>();
        _events = new Mock<IKioskEventLog>();
        _transitions.Clear();

        _engine.Setup(e => e.EnqueueTransition(_clientId, It.IsAny<GameStatus>(), It.IsAny<LaserGameStatusDTO?>(), It.IsAny<AutomationRunTag?>()))
            .Callback((Guid _, GameStatus status, LaserGameStatusDTO? _, AutomationRunTag? tag) => _transitions.Add((status, tag)));

        _results.Setup(r => r.RecordCompletedGameAsync(_clientId, It.IsAny<LaserGameStatusDTO>(), It.IsAny<DateTime?>()))
            .ReturnsAsync(Result<Guid?>.Ok(_gameId));
        _results.Setup(r => r.UpdateLateScoresAsync(_gameId, It.IsAny<LaserGameStatusDTO>()))
            .ReturnsAsync(Result<bool>.Ok(true));

        _ingest = new LaserGameStatusIngestService(_statusStore, _engine.Object, _results.Object, _captureStore, NoGunNames.Instance, _events.Object, NullLogger<LaserGameStatusIngestService>.Instance);
    }

    private static LaserGameStatusDTO Status(GameStatus status, bool replay = false) => new()
    {
        Status = status,
        IsReplay = replay,
        TotalTimeSeconds = 900,
        PlayerCount = 1,
        PlayerScores = [new PlayerScoreDTO { GunId = 1, Score = 30, Team = Team.Red }],
    };

    private Task Publish(GameStatus status, bool replay = false) => _ingest.IngestAsync(_clientId, Status(status, replay));

    private void AssertNoGameRecorded() => _results.Verify(r => r.RecordCompletedGameAsync(It.IsAny<Guid>(), It.IsAny<LaserGameStatusDTO>(), It.IsAny<DateTime?>()), Times.Never);

    [TestMethod]
    public async Task Scores_GetTheirLocationsGunNames_WhateverTheKioskSent()
    {
        GunNameTestData data = await GunNameTestData.CreateAsync();
        LaserGameStatusIngestService ingest = new(_statusStore, _engine.Object, _results.Object, _captureStore, data.Live(), _events.Object, NullLogger<LaserGameStatusIngestService>.Instance);
        LaserGameStatusDTO status = Status(GameStatus.InGame);
        status.PlayerScores = [new PlayerScoreDTO { GunId = 4, GunName = "Sent" }, new PlayerScoreDTO { GunId = 5, GunName = "Sent" }];

        await ingest.IngestAsync(data.RiversideKiosk, status);

        CollectionAssert.AreEqual(new[] { "Viper", null }, status.PlayerScores.Select(x => x.GunName).ToArray());
    }

    [TestMethod]
    public async Task ARealGame_IsRecorded_AndDrivesAutomation()
    {
        await Publish(GameStatus.InGame);
        await Publish(GameStatus.NotStarted);

        _results.Verify(r => r.RecordCompletedGameAsync(_clientId, It.IsAny<LaserGameStatusDTO>(), It.IsAny<DateTime?>()), Times.Once);
        CollectionAssert.AreEqual(new (GameStatus, AutomationRunTag?)[] { (GameStatus.InGame, null), (GameStatus.NotStarted, null) }, _transitions);
        _engine.Verify(e => e.EnqueueGameData(_clientId, It.IsAny<LaserGameStatusDTO>(), null), Times.Exactly(2));
    }

    [TestMethod]
    public async Task ARealGame_GoesOnTheKiosksTimeline_AndAReplayNever()
    {
        await Publish(GameStatus.NotStarted);
        await Publish(GameStatus.InGame, replay: true);
        await Publish(GameStatus.NotStarted, replay: true);
        await Publish(GameStatus.NotStarted);
        _events.VerifyNoOtherCalls();

        await Publish(GameStatus.InGame);
        await Publish(GameStatus.InGame);
        await Publish(GameStatus.NotStarted);
        await Publish(GameStatus.NotStarted);

        _events.Verify(x => x.GameStarted(_clientId), Times.Once);
        _events.Verify(x => x.GameEnded(_clientId, 1), Times.Once);
        _events.VerifyNoOtherCalls();
    }

    private Task PublishScore(GameStatus status, int score, bool replay = false)
    {
        LaserGameStatusDTO publish = Status(status, replay);
        publish.PlayerScores[0].Score = score;

        return _ingest.IngestAsync(_clientId, publish);
    }

    private void AssertLateScores(Times times) => _results.Verify(r => r.UpdateLateScoresAsync(It.IsAny<Guid>(), It.IsAny<LaserGameStatusDTO>()), times);

    [TestMethod]
    public async Task ScoresThatChangeAfterTheEnd_CorrectTheSavedGame_AndTellTheScreens()
    {
        int told = 0;
        _statusStore.OnGameRecorded += _ => told++;

        await PublishScore(GameStatus.InGame, 30);
        await PublishScore(GameStatus.NotStarted, 30);
        await PublishScore(GameStatus.NotStarted, 45);

        _results.Verify(r => r.UpdateLateScoresAsync(_gameId, It.Is<LaserGameStatusDTO>(x => x.PlayerScores[0].Score == 45)), Times.Once);
        _results.Verify(r => r.RecordCompletedGameAsync(_clientId, It.IsAny<LaserGameStatusDTO>(), It.IsAny<DateTime?>()), Times.Once);
        Assert.AreEqual(2, told);
    }

    [TestMethod]
    public async Task TheSameScoresRepeatedAfterTheEnd_ChangeNothing()
    {
        await PublishScore(GameStatus.InGame, 30);
        await PublishScore(GameStatus.NotStarted, 30);
        await PublishScore(GameStatus.NotStarted, 30);

        AssertLateScores(Times.Never());
    }

    [TestMethod]
    public async Task ScoresThatChangeDuringAGame_AreNotLateScores()
    {
        await PublishScore(GameStatus.InGame, 30);
        await PublishScore(GameStatus.InGame, 45);

        AssertLateScores(Times.Never());
    }

    [TestMethod]
    public async Task ScoresAfterAGameThatWasntSaved_DontGoToTheOneBefore()
    {
        await PublishScore(GameStatus.InGame, 30);
        await PublishScore(GameStatus.NotStarted, 30);

        _results.Setup(r => r.RecordCompletedGameAsync(_clientId, It.IsAny<LaserGameStatusDTO>(), It.IsAny<DateTime?>()))
            .ReturnsAsync(Result<Guid?>.Ok(null));
        await PublishScore(GameStatus.InGame, 0);
        await PublishScore(GameStatus.NotStarted, 0);
        await PublishScore(GameStatus.NotStarted, 20);

        AssertLateScores(Times.Never());
    }

    [TestMethod]
    public async Task ALateScoreThatComesWithAReconnect_IsStillSaved()
    {
        await PublishScore(GameStatus.InGame, 30);
        await PublishScore(GameStatus.NotStarted, 30);
        _statusStore.RemoveStatus(_clientId);
        await PublishScore(GameStatus.NotStarted, 45);

        AssertLateScores(Times.Once());
    }

    [TestMethod]
    public async Task ALateScoreThatCouldntBeSaved_IsTriedAgain_ThenLeftAlone()
    {
        _results.SetupSequence(r => r.UpdateLateScoresAsync(_gameId, It.IsAny<LaserGameStatusDTO>()))
            .ReturnsAsync(Result<bool>.Fail("Timed out"))
            .ReturnsAsync(Result<bool>.Ok(true));

        await PublishScore(GameStatus.InGame, 30);
        await PublishScore(GameStatus.NotStarted, 30);
        await PublishScore(GameStatus.NotStarted, 45);
        await PublishScore(GameStatus.NotStarted, 45);
        await PublishScore(GameStatus.NotStarted, 45);

        AssertLateScores(Times.Exactly(2));
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task AReplaysScores_NeverCorrectASavedGame(bool replayBefore, bool replayNow)
    {
        await PublishScore(GameStatus.InGame, 30);
        await PublishScore(GameStatus.NotStarted, 30);
        await PublishScore(GameStatus.NotStarted, 30, replayBefore);
        await PublishScore(GameStatus.NotStarted, 45, replayNow);

        AssertLateScores(Times.Never());
    }

    [TestMethod]
    public async Task AReplayedGame_IsNeverRecorded_AndNeverReachesAutomation_WithoutASession()
    {
        await Publish(GameStatus.InGame, replay: true);
        await Publish(GameStatus.NotStarted, replay: true);

        AssertNoGameRecorded();
        Assert.IsEmpty(_transitions);
        _engine.Verify(e => e.EnqueueGameData(It.IsAny<Guid>(), It.IsAny<LaserGameStatusDTO>(), It.IsAny<AutomationRunTag?>()), Times.Never);
    }

    [TestMethod]
    public async Task AReplay_StillReachesTheLiveScoreboards()
    {
        await Publish(GameStatus.InGame, replay: true);

        Assert.IsTrue(_statusStore.TryGetStatus(_clientId, out LaserGameStatusDTO? shown));
        Assert.IsTrue(shown!.IsReplay);
        Assert.AreEqual(GameStatus.InGame, shown.Status);
    }

    [TestMethod]
    public async Task AReplayWithAutomationOn_FiresAutomationTagged_ButIsStillNotRecorded()
    {
        _captureStore.StartReplaySession(_clientId, Tag);

        await Publish(GameStatus.InGame, replay: true);
        await Publish(GameStatus.NotStarted, replay: true);

        AssertNoGameRecorded();
        CollectionAssert.AreEqual(new (GameStatus, AutomationRunTag?)[] { (GameStatus.InGame, Tag), (GameStatus.NotStarted, Tag) }, _transitions);
        _engine.Verify(e => e.EnqueueGameData(_clientId, It.IsAny<LaserGameStatusDTO>(), Tag), Times.Exactly(2));
    }

    [TestMethod]
    public async Task ASessionWithoutAutomation_KeepsTheReplayAwayFromAutomation()
    {
        _captureStore.StartReplaySession(_clientId, automation: null);

        await Publish(GameStatus.InGame, replay: true);

        Assert.IsEmpty(_transitions);
    }

    [TestMethod]
    public async Task LeavingAReplayMidGame_IsNotRecordedAsARealGameEnding()
    {
        // A live game takes over mid-replay: the kiosk drops the replayed game and goes live.
        await Publish(GameStatus.InGame, replay: true);
        await Publish(GameStatus.NotStarted);

        AssertNoGameRecorded();
    }

    [TestMethod]
    public async Task AfterAReplayTheEngineNeverSaw_ItCarriesOnFromTheRealArena()
    {
        await Publish(GameStatus.InGame, replay: true);
        await Publish(GameStatus.NotStarted);   // back to live: no edge for an engine still at NotStarted
        await Publish(GameStatus.InGame);       // a real game

        CollectionAssert.AreEqual(new (GameStatus, AutomationRunTag?)[] { (GameStatus.NotStarted, null), (GameStatus.InGame, null) }, _transitions);
    }

    [TestMethod]
    public async Task ARealGameStartingStraightOverAFollowedReplay_ClosesTheReplayAsATest_ThenStartsForReal()
    {
        _captureStore.StartReplaySession(_clientId, Tag);

        await Publish(GameStatus.InGame, replay: true);
        await Publish(GameStatus.InGame);   // the kiosk's first live publish is the real game starting

        CollectionAssert.AreEqual(new (GameStatus, AutomationRunTag?)[]
        {
            (GameStatus.InGame, Tag),
            (GameStatus.NotStarted, Tag),
            (GameStatus.InGame, null),
        }, _transitions);
        AssertNoGameRecorded();
    }

    [TestMethod]
    public async Task AKioskThatDropsMidReplay_StillComesBackThroughTheHandover()
    {
        _captureStore.StartReplaySession(_clientId, Tag);

        await Publish(GameStatus.InGame, replay: true);

        // The hub clears the live store when the kiosk disconnects.
        _statusStore.RemoveStatus(_clientId);
        _captureStore.EndReplaySession(_clientId);

        await Publish(GameStatus.NotStarted);

        CollectionAssert.AreEqual(new (GameStatus, AutomationRunTag?)[] { (GameStatus.InGame, Tag), (GameStatus.NotStarted, Tag) }, _transitions);
        AssertNoGameRecorded();
    }

    [TestMethod]
    public void AnIdleReportFromBeforeTheReplay_DoesntEndItsSession()
    {
        _captureStore.StartReplaySession(_clientId, Tag);

        _captureStore.OnKioskReported(_clientId, PacketCaptureMode.Idle);
        Assert.AreEqual(Tag, _captureStore.GetReplayAutomation(_clientId));

        _captureStore.OnKioskReported(_clientId, PacketCaptureMode.Replaying);
        _captureStore.OnKioskReported(_clientId, PacketCaptureMode.Idle);
        Assert.IsNull(_captureStore.GetReplayAutomation(_clientId));
    }

    [TestMethod]
    public async Task AfterAReplayTheEngineFollowed_TheHandoverReachesItTagged_SoItsEdgesLineUpAgain()
    {
        _captureStore.StartReplaySession(_clientId, Tag);

        await Publish(GameStatus.InGame, replay: true);

        // The Admin stops the replay; the session ends before the kiosk's handover arrives.
        _captureStore.EndReplaySession(_clientId);

        await Publish(GameStatus.NotStarted);
        await Publish(GameStatus.InGame);

        CollectionAssert.AreEqual(new (GameStatus, AutomationRunTag?)[]
        {
            (GameStatus.InGame, Tag),
            (GameStatus.NotStarted, Tag),
            (GameStatus.InGame, null),
        }, _transitions);
    }

    [TestMethod]
    public async Task ARealGameAfterAReplay_IsRecorded()
    {
        await Publish(GameStatus.NotStarted, replay: true);
        await Publish(GameStatus.NotStarted);
        await Publish(GameStatus.InGame);
        await Publish(GameStatus.NotStarted);

        _results.Verify(r => r.RecordCompletedGameAsync(_clientId, It.IsAny<LaserGameStatusDTO>(), It.IsAny<DateTime?>()), Times.Once);
    }

    [TestMethod]
    public async Task AnExpiredSession_NoLongerFiresAutomation()
    {
        Lanyard.Tests.Services.Scheduling.TestClock clock = new(new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc));
        PacketCaptureStore store = new(clock);
        store.StartReplaySession(_clientId, Tag);

        clock.Advance(PacketCaptureStore.SessionLifetime + TimeSpan.FromMinutes(1));

        Assert.IsNull(store.GetReplayAutomation(_clientId));
    }
}
