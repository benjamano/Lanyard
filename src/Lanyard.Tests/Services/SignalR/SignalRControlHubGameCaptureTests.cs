using Lanyard.Tests.Services.LaserGuns;
using Lanyard.Application.Services.AudioClips;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Clients;
using Lanyard.Application.Services.VideoStreaming;
using Lanyard.Application.SignalR;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.SignalR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.SignalR;

/// <summary>
/// Covers the InGame -> NotStarted edge detection in UpdateLaserGameStatus.
/// </summary>
/// <remarks>
/// This lives at the hub rather than in GameResultService because the guard has to be there:
/// the kiosk keeps republishing a finished game's scores for the whole idle period afterwards
/// (GameStateService only clears them on the next game start), so anything less than strict edge
/// triggering writes the same game once per heartbeat.
/// </remarks>
[TestClass]
public class SignalRControlHubGameCaptureTests
{
    private const string TestConnectionId = "test-connection";

    private static DbContextOptions<ApplicationDbContext> GetInMemoryOptions()
    {
        return new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
    }

    private static ISystemDbContextFactory GetFactory(DbContextOptions<ApplicationDbContext> options)
    {
        Mock<ISystemDbContextFactory> factoryMock = new();
        factoryMock.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ApplicationDbContext(options));

        return factoryMock.Object;
    }

    private static SignalRControlHub BuildHub(
        Guid clientId,
        Mock<IGameResultService> gameResultServiceMock,
        out ILaserGameStatusStore statusStore)
    {
        return BuildHub(clientId, gameResultServiceMock, out statusStore, out _);
    }

    private static SignalRControlHub BuildHub(
        Guid clientId,
        Mock<IGameResultService> gameResultServiceMock,
        out ILaserGameStatusStore statusStore,
        out AutomationEngineService automationEngine)
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        ISystemDbContextFactory factory = GetFactory(options);

        Mock<IClientService> clientServiceMock = new();
        clientServiceMock.Setup(x => x.GetClientIdFromConnectionIdAsync(TestConnectionId))
            .ReturnsAsync(Result<Guid>.Ok(clientId));

        statusStore = new LaserGameStatusStore();

        MusicPlayerService playerService = new(
            Mock.Of<IHubContext<SignalRControlHub>>(),
            factory,
            Mock.Of<IServiceScopeFactory>(),
            NullLogger<MusicPlayerService>.Instance);

        AutomationEngineService automationEngineService = new(
            factory, [], new LaserGameStatusStore(), new Lanyard.Tests.Services.OperationsAlerts.RecordingOperationsAlertWriter(), TimeProvider.System, NullLogger<AutomationEngineService>.Instance, new Lanyard.Tests.Services.Automation.NoPartiesSchedule());
        automationEngine = automationEngineService;

        SignalRProjectionControlHubEvents hubEvents = new(Mock.Of<IServiceScopeFactory>());

        Mock<HubCallerContext> hubCallerContextMock = new();
        hubCallerContextMock.Setup(x => x.Items).Returns(new Dictionary<object, object?>());
        hubCallerContextMock.SetupGet(x => x.ConnectionId).Returns(TestConnectionId);

        return new SignalRControlHub(
            NullLogger<SignalRControlHub>.Instance,
            playerService,
            clientServiceMock.Object,
            statusStore,
            hubEvents,
            automationEngineService,
            Mock.Of<IDmxClientService>(),
            Mock.Of<IClientZoneScoreboardService>(),
            Mock.Of<IVideoStreamTokenService>(),
            gameResultServiceMock.Object,
            Mock.Of<IKioskMediaTokenService>(),
            new KioskConnectionRegistry(),
            Mock.Of<IKioskHealthService>(),
            Mock.Of<IAudioClipPlaybackService>(),
            new KioskFleetEventBus(),
            new LaserGameStatusIngestService(statusStore, automationEngineService, gameResultServiceMock.Object, new PacketCaptureStore(TimeProvider.System), NoGunNames.Instance, Lanyard.Tests.Services.Clients.NoKioskEvents.Instance, NullLogger<LaserGameStatusIngestService>.Instance),
            new PacketCaptureStore(TimeProvider.System),
            Lanyard.Tests.Services.Clients.NoKioskEvents.Instance)
        {
            Context = hubCallerContextMock.Object
        };
    }

    private static LaserGameStatusDTO BuildStatus(GameStatus status, bool withScores = true)
    {
        return new LaserGameStatusDTO
        {
            Status = status,
            TotalTimeSeconds = 600,
            PlayerCount = withScores ? 1 : 0,
            PlayerScores = withScores
                ? [new PlayerScoreDTO { GunId = 1, Score = 500, Accuracy = 40, Team = Team.Red }]
                : []
        };
    }

    [TestMethod]
    public void UpdateLaserGameStatus_HubMethodName_MatchesTheNameKiosksCall()
    {
        Assert.AreEqual(ClientHubMethods.UpdateLaserGameStatus, nameof(SignalRControlHub.UpdateLaserGameStatus));
    }

    [TestMethod]
    public async Task UpdateLaserGameStatus_RecordsGameOnInGameToNotStartedEdge()
    {
        Guid clientId = Guid.NewGuid();
        Mock<IGameResultService> gameResultServiceMock = new();
        gameResultServiceMock
            .Setup(x => x.RecordCompletedGameAsync(It.IsAny<Guid>(), It.IsAny<LaserGameStatusDTO>(), It.IsAny<DateTime?>()))
            .ReturnsAsync(Result<Guid?>.Ok(Guid.NewGuid()));

        SignalRControlHub hub = BuildHub(clientId, gameResultServiceMock, out _);

        await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.InGame));
        await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.NotStarted));

        gameResultServiceMock.Verify(
            x => x.RecordCompletedGameAsync(clientId, It.IsAny<LaserGameStatusDTO>(), It.IsAny<DateTime?>()),
            Times.Once);
    }

    [TestMethod]
    public async Task UpdateLaserGameStatus_RecordsGameWithNonZeroDuration()
    {
        // Regression guard for GameStateService.HandleGameEnded() (client-side, not reachable
        // from this test project): it must fire its edge-triggered publish before zeroing
        // TotalTimeSeconds/TimeRemainingSeconds, otherwise every completed game would be
        // recorded with DurationSeconds = 0. This asserts the hub forwards whatever duration
        // the incoming DTO carries rather than discarding/zeroing it during edge detection.
        Guid clientId = Guid.NewGuid();
        Mock<IGameResultService> gameResultServiceMock = new();
        gameResultServiceMock
            .Setup(x => x.RecordCompletedGameAsync(It.IsAny<Guid>(), It.IsAny<LaserGameStatusDTO>(), It.IsAny<DateTime?>()))
            .ReturnsAsync(Result<Guid?>.Ok(Guid.NewGuid()));

        SignalRControlHub hub = BuildHub(clientId, gameResultServiceMock, out _);

        await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.InGame));
        await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.NotStarted));

        gameResultServiceMock.Verify(
            x => x.RecordCompletedGameAsync(clientId, It.Is<LaserGameStatusDTO>(dto => dto.TotalTimeSeconds > 0), It.IsAny<DateTime?>()),
            Times.Once);
    }

    [TestMethod]
    public async Task UpdateLaserGameStatus_DoesNotRecordAgainOnRepeatedNotStartedHeartbeats()
    {
        Guid clientId = Guid.NewGuid();
        Mock<IGameResultService> gameResultServiceMock = new();
        gameResultServiceMock
            .Setup(x => x.RecordCompletedGameAsync(It.IsAny<Guid>(), It.IsAny<LaserGameStatusDTO>(), It.IsAny<DateTime?>()))
            .ReturnsAsync(Result<Guid?>.Ok(Guid.NewGuid()));

        SignalRControlHub hub = BuildHub(clientId, gameResultServiceMock, out _);

        await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.InGame));
        await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.NotStarted));

        // The kiosk goes on publishing the same finished scores while the zone sits idle.
        await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.NotStarted));
        await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.NotStarted));

        gameResultServiceMock.Verify(
            x => x.RecordCompletedGameAsync(It.IsAny<Guid>(), It.IsAny<LaserGameStatusDTO>(), It.IsAny<DateTime?>()),
            Times.Once);
    }

    [TestMethod]
    public async Task UpdateLaserGameStatus_DoesNotRecordWhileGameIsStillRunning()
    {
        Guid clientId = Guid.NewGuid();
        Mock<IGameResultService> gameResultServiceMock = new();

        SignalRControlHub hub = BuildHub(clientId, gameResultServiceMock, out _);

        await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.NotStarted));
        await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.InGame));
        await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.InGame));

        gameResultServiceMock.Verify(
            x => x.RecordCompletedGameAsync(It.IsAny<Guid>(), It.IsAny<LaserGameStatusDTO>(), It.IsAny<DateTime?>()),
            Times.Never);
    }

    [TestMethod]
    public async Task UpdateLaserGameStatus_RecordsEachGameSeparatelyAcrossConsecutiveGames()
    {
        Guid clientId = Guid.NewGuid();
        Mock<IGameResultService> gameResultServiceMock = new();
        gameResultServiceMock
            .Setup(x => x.RecordCompletedGameAsync(It.IsAny<Guid>(), It.IsAny<LaserGameStatusDTO>(), It.IsAny<DateTime?>()))
            .ReturnsAsync(Result<Guid?>.Ok(Guid.NewGuid()));

        SignalRControlHub hub = BuildHub(clientId, gameResultServiceMock, out _);

        await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.InGame));
        await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.NotStarted));
        await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.InGame));
        await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.NotStarted));

        gameResultServiceMock.Verify(
            x => x.RecordCompletedGameAsync(It.IsAny<Guid>(), It.IsAny<LaserGameStatusDTO>(), It.IsAny<DateTime?>()),
            Times.Exactly(2));
    }

    [TestMethod]
    public async Task UpdateLaserGameStatus_HandsTheEngineTheGameData_ForScoreAndTimeRules()
    {
        Guid clientId = Guid.NewGuid();
        Mock<IGameResultService> gameResultServiceMock = new();
        SignalRControlHub hub = BuildHub(clientId, gameResultServiceMock, out _, out AutomationEngineService engine);

        LaserGameStatusDTO status = BuildStatus(GameStatus.InGame);
        status.TimeRemainingSeconds = 240;

        await hub.UpdateLaserGameStatus(status);

        // The engine hasn't loaded its rules yet, so it queues the snapshot for the consumer to judge.
        Assert.IsTrue(engine.GameDataReader.TryRead(out GameDataEvent? ev));
        Assert.AreEqual(clientId, ev!.ClientId);
    }

    [TestMethod]
    public async Task UpdateLaserGameStatus_GivesTheEngineTheFinalScores_WhenAGameEnds()
    {
        Guid clientId = Guid.NewGuid();
        Mock<IGameResultService> gameResultServiceMock = new();
        gameResultServiceMock
            .Setup(x => x.RecordCompletedGameAsync(It.IsAny<Guid>(), It.IsAny<LaserGameStatusDTO>(), It.IsAny<DateTime?>()))
            .ReturnsAsync(Result<Guid?>.Ok(Guid.NewGuid()));
        SignalRControlHub hub = BuildHub(clientId, gameResultServiceMock, out _, out AutomationEngineService engine);

        await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.InGame));
        await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.NotStarted));

        Assert.IsTrue(engine.Reader.TryRead(out GameStatusTransitionEvent? started));
        Assert.IsNull(started!.FinalSnapshot, "Only the edge that ends a game carries scores.");

        Assert.IsTrue(engine.Reader.TryRead(out GameStatusTransitionEvent? ended));
        Assert.IsNotNull(ended!.FinalSnapshot);
        Assert.AreEqual(500, ended.FinalSnapshot.Players.Single().Score);
        Assert.AreEqual(Team.Red, ended.FinalSnapshot.Players.Single().Team);
    }

    [TestMethod]
    public async Task UpdateLaserGameStatus_PassesTheStartTimeItSaw_WhenTheGameEnds()
    {
        Guid clientId = Guid.NewGuid();
        Mock<IGameResultService> gameResultServiceMock = new();
        DateTime? recordedStart = null;
        gameResultServiceMock
            .Setup(x => x.RecordCompletedGameAsync(It.IsAny<Guid>(), It.IsAny<LaserGameStatusDTO>(), It.IsAny<DateTime?>()))
            .Callback<Guid, LaserGameStatusDTO, DateTime?>((_, _, start) => recordedStart = start)
            .ReturnsAsync(Result<Guid?>.Ok(Guid.NewGuid()));

        SignalRControlHub hub = BuildHub(clientId, gameResultServiceMock, out ILaserGameStatusStore store);

        await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.NotStarted));
        DateTime beforeStart = DateTime.UtcNow;
        await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.InGame));
        DateTime afterStart = DateTime.UtcNow;

        Assert.IsTrue(store.TryGetGameStart(clientId, out DateTime marked));
        Assert.IsTrue(marked >= beforeStart && marked <= afterStart);

        // Later InGame reports in the same game must not move the start.
        await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.InGame));
        await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.NotStarted));

        Assert.AreEqual(marked, recordedStart);
    }

    [TestMethod]
    public async Task UpdateLaserGameStatus_DoesNotMarkAStart_WhenTheFirstReportIsMidGame()
    {
        // A restart or reconnect mid-game: the server never saw the start, so it saves none and
        // the history shows an estimate (marked ≈) instead of a guess presented as exact.
        Guid clientId = Guid.NewGuid();
        Mock<IGameResultService> gameResultServiceMock = new();
        SignalRControlHub hub = BuildHub(clientId, gameResultServiceMock, out ILaserGameStatusStore store);

        LaserGameStatusDTO midGame = BuildStatus(GameStatus.InGame);
        midGame.TimeRemainingSeconds = 400;

        await hub.UpdateLaserGameStatus(midGame);

        Assert.IsFalse(store.TryGetGameStart(clientId, out _));
    }

    [TestMethod]
    public async Task UpdateLaserGameStatus_ClearsTheStart_OnceTheGameEnds()
    {
        Guid clientId = Guid.NewGuid();
        Mock<IGameResultService> gameResultServiceMock = new();
        gameResultServiceMock
            .Setup(x => x.RecordCompletedGameAsync(It.IsAny<Guid>(), It.IsAny<LaserGameStatusDTO>(), It.IsAny<DateTime?>()))
            .ReturnsAsync(Result<Guid?>.Ok(Guid.NewGuid()));
        SignalRControlHub hub = BuildHub(clientId, gameResultServiceMock, out ILaserGameStatusStore store);

        await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.NotStarted));
        await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.InGame));
        await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.NotStarted));

        // Otherwise a later game whose start the server missed would be saved with this one's.
        Assert.IsFalse(store.TryGetGameStart(clientId, out _));
    }

    [TestMethod]
    public async Task UpdateLaserGameStatus_RaisesGameRecorded_OnlyWhenAGameWasSaved()
    {
        Guid clientId = Guid.NewGuid();
        Mock<IGameResultService> gameResultServiceMock = new();
        gameResultServiceMock
            .SetupSequence(x => x.RecordCompletedGameAsync(It.IsAny<Guid>(), It.IsAny<LaserGameStatusDTO>(), It.IsAny<DateTime?>()))
            .ReturnsAsync(Result<Guid?>.Ok(Guid.NewGuid()))
            .ReturnsAsync(Result<Guid?>.Ok(null))
            .ReturnsAsync(Result<Guid?>.Fail("boom"));

        SignalRControlHub hub = BuildHub(clientId, gameResultServiceMock, out ILaserGameStatusStore store);

        List<Guid> recorded = [];
        store.OnGameRecorded += recorded.Add;

        for (int i = 0; i < 3; i++)
        {
            await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.InGame));
            await hub.UpdateLaserGameStatus(BuildStatus(GameStatus.NotStarted));
        }

        CollectionAssert.AreEqual(new List<Guid> { clientId }, recorded);
    }
}
