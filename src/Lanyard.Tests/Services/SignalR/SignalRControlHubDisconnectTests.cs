using Lanyard.Application.Services.AudioClips;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Clients;
using Lanyard.Application.Services.VideoStreaming;
using Lanyard.Application.SignalR;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.SignalR;

/// <summary>
/// Covers OnDisconnectedAsync's guard against clearing a client's live laser-game status when
/// the disconnecting socket has already been superseded by a newer reconnect. Without this
/// guard, a stale connection's disconnect event firing after the client has already reconnected
/// wipes out the status the newer connection just published - reproduced live by connecting two
/// overlapping SignalR clients against a running dev server during manual verification.
/// </summary>
[TestClass]
public class SignalRControlHubDisconnectTests
{
    private const string StaleConnectionId = "stale-connection";
    private const string CurrentConnectionId = "current-connection";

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
        string disconnectingConnectionId,
        string currentMostRecentConnectionId,
        out ILaserGameStatusStore statusStore,
        out Mock<IClientService> clientService,
        IKioskFleetEventBus? fleetEvents = null,
        IKioskEventLog? kioskEvents = null)
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        ISystemDbContextFactory factory = GetFactory(options);

        Client client = new()
        {
            Id = clientId,
            Name = "Test Kiosk",
            MostRecentConnectionId = currentMostRecentConnectionId
        };

        Mock<IClientService> clientServiceMock = new();
        clientServiceMock.Setup(x => x.GetClientIdFromConnectionIdAsync(disconnectingConnectionId))
            .ReturnsAsync(Result<Guid>.Ok(clientId));
        clientServiceMock.Setup(x => x.GetClientFromIdAsync(clientId))
            .ReturnsAsync(Result<Client?>.Ok(client));
        clientServiceMock.Setup(x => x.RecordDisconnectAsync(clientId, It.IsAny<string>(), It.IsAny<DateTime>()))
            .ReturnsAsync((Guid _, string connectionId, DateTime _) => Result<bool>.Ok(connectionId == currentMostRecentConnectionId));

        clientService = clientServiceMock;

        statusStore = new LaserGameStatusStore();

        MusicPlayerService playerService = new(
            Mock.Of<IHubContext<SignalRControlHub>>(),
            factory,
            Mock.Of<IServiceScopeFactory>(),
            NullLogger<MusicPlayerService>.Instance);

        AutomationEngineService automationEngineService = new(
            factory, [], new LaserGameStatusStore(), new Lanyard.Tests.Services.OperationsAlerts.RecordingOperationsAlertWriter(), TimeProvider.System, NullLogger<AutomationEngineService>.Instance, new Lanyard.Tests.Services.Automation.NoPartiesSchedule());

        SignalRProjectionControlHubEvents hubEvents = new(Mock.Of<IServiceScopeFactory>());

        Mock<HubCallerContext> hubCallerContextMock = new();
        hubCallerContextMock.Setup(x => x.Items).Returns(new Dictionary<object, object?>());
        hubCallerContextMock.SetupGet(x => x.ConnectionId).Returns(disconnectingConnectionId);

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
            Mock.Of<IGameResultService>(),
            Mock.Of<IKioskMediaTokenService>(),
            new KioskConnectionRegistry(),
            Mock.Of<IKioskHealthService>(),
            Mock.Of<IAudioClipPlaybackService>(),
            fleetEvents ?? new KioskFleetEventBus(),
            Mock.Of<ILaserGameStatusIngestService>(),
            new PacketCaptureStore(TimeProvider.System),
            kioskEvents ?? Mock.Of<IKioskEventLog>())
        {
            Context = hubCallerContextMock.Object,
            Groups = Mock.Of<IGroupManager>()
        };
    }

    [TestMethod]
    public async Task OnDisconnectedAsync_DoesNotClearStatus_WhenConnectionHasAlreadyBeenSuperseded()
    {
        Guid clientId = Guid.NewGuid();

        // The client has already reconnected on CurrentConnectionId by the time
        // StaleConnectionId's disconnect event fires - the exact race a flaky reconnect
        // produces.
        SignalRControlHub hub = BuildHub(clientId, StaleConnectionId, CurrentConnectionId, out ILaserGameStatusStore statusStore, out _);

        statusStore.UpdateStatus(clientId, new LaserGameStatusDTO
        {
            ClientId = clientId,
            Status = GameStatus.NotStarted,
            TimeRemainingSeconds = 599,
            TotalTimeSeconds = 600
        });

        await hub.OnDisconnectedAsync(null);

        Assert.IsTrue(
            statusStore.TryGetStatus(clientId, out LaserGameStatusDTO? status),
            "The stale connection's disconnect should not have cleared the status published by the newer connection.");
        Assert.AreEqual(600, status!.TotalTimeSeconds);
    }

    [TestMethod]
    public async Task OnDisconnectedAsync_ClearsStatus_WhenConnectionIsStillCurrent()
    {
        Guid clientId = Guid.NewGuid();

        // The disconnecting connection is still the client's one and only connection - a
        // genuine disconnect, so the status should be cleared.
        SignalRControlHub hub = BuildHub(clientId, CurrentConnectionId, CurrentConnectionId, out ILaserGameStatusStore statusStore, out _);

        statusStore.UpdateStatus(clientId, new LaserGameStatusDTO
        {
            ClientId = clientId,
            Status = GameStatus.NotStarted,
            TimeRemainingSeconds = 599,
            TotalTimeSeconds = 600
        });

        await hub.OnDisconnectedAsync(null);

        Assert.IsFalse(
            statusStore.TryGetStatus(clientId, out _),
            "Disconnecting the client's actual current connection should clear its status.");
    }

    [TestMethod]
    public async Task OnDisconnectedAsync_RecordsTheDisconnectWithoutRewritingTheClientRow()
    {
        Guid clientId = Guid.NewGuid();
        SignalRControlHub hub = BuildHub(clientId, StaleConnectionId, CurrentConnectionId, out _, out Mock<IClientService> clientService);

        await hub.OnDisconnectedAsync(null);

        // The old whole-row write lost a reconnect that landed between its read and its write.
        clientService.Verify(x => x.RecordDisconnectAsync(clientId, StaleConnectionId, It.IsAny<DateTime>()), Times.Once);
        clientService.Verify(x => x.UpdateClientAsync(It.IsAny<Client>()), Times.Never);
    }

    [TestMethod]
    [DataRow(CurrentConnectionId, 1)]
    [DataRow(StaleConnectionId, 0)]
    public async Task OnDisconnectedAsync_GoesOnTheTimeline_OnlyWhenTheKioskHasReallyGone(string closing, int times)
    {
        Guid clientId = Guid.NewGuid();
        Mock<IKioskEventLog> kioskEvents = new();
        SignalRControlHub hub = BuildHub(clientId, closing, CurrentConnectionId, out _, out Mock<IClientService> clientService, kioskEvents: kioskEvents.Object);
        clientService.Setup(x => x.RecordDisconnectAsync(clientId, closing, It.IsAny<DateTime>())).ReturnsAsync(Result<bool>.Ok(closing == CurrentConnectionId));

        await hub.OnDisconnectedAsync(null);

        kioskEvents.Verify(x => x.Disconnected(clientId), Times.Exactly(times));
    }

    [TestMethod]
    public async Task OnDisconnectedAsync_TellsTheKiosksCompanysPages()
    {
        KioskFleetEventBus fleetEvents = new();
        List<int> published = [];
        fleetEvents.OnChanged += published.Add;

        SignalRControlHub hub = BuildHub(Guid.NewGuid(), CurrentConnectionId, CurrentConnectionId, out _, out _, fleetEvents);

        // What OnConnectedAsync left behind for this connection.
        hub.Context.Items["CompanyId"] = 9;

        await hub.OnDisconnectedAsync(null);

        CollectionAssert.AreEqual(new[] { 9 }, published, "The Clients page should show the kiosk going offline straight away.");
    }

    [TestMethod]
    public async Task OnDisconnectedAsync_PublishesNothing_ForAConnectionThatNeverFinishedConnecting()
    {
        KioskFleetEventBus fleetEvents = new();
        List<int> published = [];
        fleetEvents.OnChanged += published.Add;

        SignalRControlHub hub = BuildHub(Guid.NewGuid(), CurrentConnectionId, CurrentConnectionId, out _, out _, fleetEvents);

        await hub.OnDisconnectedAsync(null);

        Assert.AreEqual(0, published.Count);
    }
}
