using Lanyard.Application.Services;
using Lanyard.Application.Services.AudioClips;
using Lanyard.Application.Services.Clients;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using NAudio.Wave;

namespace Lanyard.Tests.Services.Clients;

[TestClass]
public class KioskNightlyTestHostedServiceTests
{
    private static readonly DateTime Due = new(2026, 12, 28, 4, 5, 0, DateTimeKind.Utc);

    private readonly DbContextOptions<ApplicationDbContext> _options = SchedulingTestHelpers.GetInMemoryOptions();
    private readonly TestClock _clock = new(Due);
    private readonly Mock<IKioskSelfTestExecutor> _executor = new();
    private readonly Mock<IMusicPlayerService> _music = new();
    private readonly Mock<IAudioClipPlaybackService> _clips = new();
    private readonly Mock<IPacketCaptureStore> _recordings = new();
    private readonly LaserGameStatusStore _laserGames = new();
    private readonly Guid _kioskId = Guid.NewGuid();
    private readonly Guid _arenaId = Guid.NewGuid();

    private ClientDiagnosticsStore _diagnostics = null!;
    private KioskNightlyTestHostedService _service = null!;

    [TestInitialize]
    public async Task SetupAsync()
    {
        _executor.Setup(x => x.RunAsync(It.IsAny<Client>(), It.IsAny<SelfTestParts>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClientSelfTestRun());
        _diagnostics = new ClientDiagnosticsStore(_clock);
        _service = new KioskNightlyTestHostedService(new SystemDbContextFactory(_options), _executor.Object, _diagnostics, _music.Object, _clips.Object,
            _laserGames, _recordings.Object, _clock, NullLogger<KioskNightlyTestHostedService>.Instance);

        await using ApplicationDbContext ctx = new(_options);
        ctx.Companies.Add(new Company { Id = 7, Name = "Funhouse" });
        ctx.Clients.AddRange(Kiosk(_kioskId, "Lobby", "lobby"), Kiosk(_arenaId, "Arena", "arena", x => x.NightlyTestEnabled = false));
        await ctx.SaveChangesAsync();
    }

    private static Client Kiosk(Guid id, string name, string connection, Action<Client>? change = null)
    {
        Client kiosk = new()
        {
            Id = id,
            CompanyId = 7,
            LocationId = 3,
            Name = name,
            MostRecentConnectionId = connection,
            LastLogin = Due.AddMinutes(-4),
            ReportedClientVersion = "1.0.58",
            AutoRestartEnabled = true,
            AutoRestartIntervalUnit = RestartIntervalUnit.Day,
            AutoRestartIntervalCount = 1,
            AutoRestartTimeOfDay = new TimeOnly(4, 0),
            NightlyTestEnabled = true,
            NightlyTestAfterRestart = true,
            NightlyTestParts = SelfTestParts.Speakers
        };
        change?.Invoke(kiosk);

        return kiosk;
    }

    private async Task ChangeAsync(Action<Client> change)
    {
        await using ApplicationDbContext ctx = new(_options);
        change(await ctx.Clients.SingleAsync(x => x.Id == _kioskId));
        await ctx.SaveChangesAsync();
    }

    private Task<int> SweepAsync(params string[] connected) => _service.RunSweepAsync(connected.Length > 0 ? connected : ["lobby", "arena"]);

    private void AssertRan(int times) =>
        _executor.Verify(x => x.RunAsync(It.Is<Client>(c => c.Id == _kioskId), SelfTestParts.Speakers, null, true, It.IsAny<CancellationToken>()), Times.Exactly(times));

    private void AssertSkipped(string reason) =>
        _executor.Verify(x => x.RecordSkippedAsync(It.Is<Client>(c => c.Id == _kioskId), reason), Times.Once);

    // The block stays for the whole hour, then it's skipped with this reason, once.
    private async Task AssertWaitsThenSkipsAsync(string reason, params string[] connected)
    {
        Assert.AreEqual(0, await SweepAsync(connected));
        _clock.Advance(TimeSpan.FromMinutes(59));
        Assert.AreEqual(0, await SweepAsync(connected));
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual(1, await SweepAsync(connected));
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual(0, await SweepAsync(connected));

        AssertSkipped(reason);
        AssertRan(0);
    }

    [TestMethod]
    public async Task RunsOncePerNight_AndOnlyTheKiosksThatHaveItOn()
    {
        Assert.AreEqual(1, await SweepAsync());
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual(0, await SweepAsync());
        AssertRan(1);
        _executor.Verify(x => x.RunAsync(It.Is<Client>(c => c.Id == _arenaId), It.IsAny<SelfTestParts>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);

        _clock.UtcNow = Due.AddDays(1);
        Assert.AreEqual(1, await SweepAsync());
        AssertRan(2);
    }

    [TestMethod]
    public async Task NotDueYet_DoesNothing()
    {
        _clock.UtcNow = Due.AddSeconds(-30);

        Assert.AreEqual(0, await SweepAsync());
    }

    [TestMethod]
    public async Task ATestThatBreaks_IsntTriedAgainTheSameNight()
    {
        _executor.Setup(x => x.RunAsync(It.IsAny<Client>(), It.IsAny<SelfTestParts>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Database unavailable"));

        Assert.AreEqual(0, await SweepAsync());
        _clock.Advance(TimeSpan.FromMinutes(1));
        await SweepAsync();

        AssertRan(1);
        _clock.Advance(ClientDiagnosticsStore.SelfTestCooldown);
        Assert.IsTrue(_diagnostics.TryBeginSelfTest(_kioskId, out _), "It let go of the kiosk");
    }

    [TestMethod]
    public async Task Offline_WaitsAnHour_ThenSkips() => await AssertWaitsThenSkipsAsync("The kiosk was offline", "arena");

    [TestMethod]
    public async Task BackFromALateRestart_WaitsForItToSettle()
    {
        await ChangeAsync(x => x.LastLogin = Due.AddMinutes(-1));

        Assert.AreEqual(0, await SweepAsync());
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual(1, await SweepAsync());
        AssertRan(1);
    }

    // The store stamps it with the real time, so set it after.
    private void InGameSince(DateTime lastUpdateUtc)
    {
        LaserGameStatusDTO status = new() { ClientId = _arenaId, Status = GameStatus.InGame };
        _laserGames.UpdateStatus(_arenaId, status);
        status.LastUpdateUtc = lastUpdateUtc;
    }

    [TestMethod]
    public async Task AGameOnTheSamePremises_WaitsAnHour_ThenSkips()
    {
        InGameSince(Due);

        await AssertWaitsThenSkipsAsync("A laser game was still on after an hour");
    }

    [TestMethod]
    public async Task AGameThatNeverEnded_BecauseItsBoxWasSwitchedOff_DoesntHoldItUp()
    {
        InGameSince(Due);
        _laserGames.MarkGameStarted(_arenaId, Due.AddHours(-7));

        await SweepAsync();

        AssertRan(1);
    }

    [TestMethod]
    public async Task AGameNobodySawStart_DoesntHoldItUpForever()
    {
        InGameSince(Due.AddHours(-7));

        await SweepAsync();

        AssertRan(1);
    }

    [TestMethod]
    public async Task AnAnnouncementCutOffByARestart_DoesntHoldItUp()
    {
        _clips.Setup(x => x.GetNowPlaying(_kioskId)).Returns(new AudioClipNowPlaying(Guid.NewGuid(), Guid.NewGuid(), "Closing soon", default, Due.AddHours(-6)));

        await SweepAsync();

        AssertRan(1);
    }

    [TestMethod]
    public async Task Music_WaitsAnHour_ThenSkips()
    {
        _music.Setup(x => x.GetCurrentPlaybackState(_kioskId)).Returns(PlaybackState.Playing);

        await AssertWaitsThenSkipsAsync("Music was still playing after an hour");
    }

    [TestMethod]
    public async Task AnAnnouncement_IsWaitedFor_ThenItRuns()
    {
        _clips.Setup(x => x.GetNowPlaying(_kioskId)).Returns(new AudioClipNowPlaying(Guid.NewGuid(), Guid.NewGuid(), "Closing soon", default, Due));
        Assert.AreEqual(0, await SweepAsync());

        _clips.Setup(x => x.GetNowPlaying(_kioskId)).Returns((AudioClipNowPlaying?)null);
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual(1, await SweepAsync());
        AssertRan(1);
    }

    [TestMethod]
    public async Task AReplay_WaitsAnHour_ThenSkips()
    {
        _recordings.Setup(x => x.GetState(_kioskId)).Returns(new PacketCaptureStateDTO { Mode = PacketCaptureMode.Replaying });

        await AssertWaitsThenSkipsAsync("A game was still being recorded or replayed after an hour");
    }

    [TestMethod]
    public async Task AFinishedReplay_DoesntHoldItUp()
    {
        _recordings.Setup(x => x.GetState(_kioskId)).Returns(new PacketCaptureStateDTO { Mode = PacketCaptureMode.ReplayFinished });

        await SweepAsync();

        AssertRan(1);
    }

    [TestMethod]
    public async Task AKioskTooOldToBeAskedForPart_IsListedAsSkipped_NotTested()
    {
        await ChangeAsync(x => x.ReportedClientVersion = "1.0.57");

        await SweepAsync();

        AssertSkipped("The kiosk needs version 1.0.58");
        AssertRan(0);
    }

    [TestMethod]
    public async Task AWeeklyRestart_TestsOnlyTheNightItRestarts()
    {
        await ChangeAsync(x => x.AutoRestartIntervalUnit = RestartIntervalUnit.Week);
        Assert.AreEqual(0, await SweepAsync());

        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.KioskEvents.AddRange(
                new KioskEvent { Id = Guid.NewGuid(), CompanyId = 7, ClientId = _kioskId, Kind = KioskEventKind.PcRestarted, Cause = KioskEventCause.Scheduled, AtUtc = Due.AddMinutes(-5) },
                new KioskEvent { Id = Guid.NewGuid(), CompanyId = 7, ClientId = _kioskId, Kind = KioskEventKind.PcRestarted, Cause = KioskEventCause.Unexpected, AtUtc = Due.AddMinutes(-1) });
            await ctx.SaveChangesAsync();
        }

        Assert.AreEqual(1, await SweepAsync());
        AssertRan(1);

        // Windows finishing an update, close enough to the restart's time to look like it.
        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.KioskEvents.Add(new KioskEvent { Id = Guid.NewGuid(), CompanyId = 7, ClientId = _kioskId, Kind = KioskEventKind.PcRestarted, Cause = KioskEventCause.Scheduled, AtUtc = Due.AddMinutes(10) });
            await ctx.SaveChangesAsync();
        }

        _clock.Advance(TimeSpan.FromMinutes(20));
        Assert.AreEqual(0, await SweepAsync());
    }

    [TestMethod]
    public async Task TheDemoCompany_IsLeftAlone()
    {
        await using (ApplicationDbContext ctx = new(_options))
        {
            (await ctx.Companies.SingleAsync(x => x.Id == 7)).IsDemo = true;
            await ctx.SaveChangesAsync();
        }

        Assert.AreEqual(0, await SweepAsync());
    }
}
