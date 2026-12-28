using Lanyard.Application.Services;
using Lanyard.Application.Services.Clients;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Clients;

// The purge uses ExecuteDeleteAsync, which EF InMemory doesn't support, so this runs on SQLite.
[TestClass]
public class KioskEventHostedServiceTests
{
    // Four in the morning.
    private static readonly DateTime Now = new(2026, 12, 27, 4, 0, 0, DateTimeKind.Utc);

    private readonly Guid _kiosk = Guid.NewGuid();
    private readonly TestClock _clock = new(Now);
    private readonly CancellationTokenSource _stopping = new();

    private SqliteConnection _connection = null!;
    private DbContextOptions<ApplicationDbContext> _options = null!;
    private Mock<ISystemDbContextFactory> _factory = null!;
    private Mock<IProjectionProgramRunnerService> _shows = null!;
    private KioskEventLog _log = null!;
    private KioskEventHostedService _service = null!;

    [TestInitialize]
    public async Task Setup()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        await _connection.OpenAsync();
        _options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options;

        await using ApplicationDbContext ctx = new(_options);
        await ctx.Database.EnsureCreatedAsync();
        ctx.Companies.Add(new Company { Id = ApplicationDbContext.SeedPlay2DayCompanyId, Name = "Play2Day" });
        ctx.Companies.Add(new Company { Id = 50, Name = "Other Co" });
        ctx.Clients.Add(new Client { Id = _kiosk, CompanyId = 50, Name = "Arena PC", AutoRestartEnabled = true, AutoRestartTimeOfDay = new TimeOnly(4, 0) });
        await ctx.SaveChangesAsync();

        _factory = new Mock<ISystemDbContextFactory>();
        _factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(_options));

        _shows = new Mock<IProjectionProgramRunnerService>();
        _log = new KioskEventLog(_clock, Mock.Of<IHostApplicationLifetime>(x => x.ApplicationStopping == _stopping.Token));
        _service = new KioskEventHostedService(
            _log, _shows.Object, _factory.Object, Options.Create(new KioskTimelineOptions()), _clock, NullLogger<KioskEventHostedService>.Instance);
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await _connection.DisposeAsync();
        _stopping.Dispose();
    }

    private async Task<List<KioskEvent>> SavedAsync()
    {
        await _service.SaveAsync(CancellationToken.None);
        await using ApplicationDbContext ctx = new(_options);

        return await ctx.KioskEvents.AsNoTracking().OrderBy(x => x.AtUtc).ToListAsync();
    }

    [TestMethod]
    public async Task Events_BelongToTheirKiosksCompany_AndOneForNoKioskLosesNothingElse()
    {
        _log.ScreenStarted(Guid.NewGuid(), 0, Guid.NewGuid());
        _log.GameEnded(_kiosk, 14);

        KioskEvent only = (await SavedAsync()).Single();
        Assert.AreEqual((50, _kiosk, KioskEventKind.GameEnded, 14, Now), (only.CompanyId, only.ClientId, only.Kind, only.GunCount!.Value, only.AtUtc));
    }

    [TestMethod]
    public async Task ADatabaseThatFails_NeverReachesTheKiosk_AndLaterEventsAreKept()
    {
        _factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("down"));

        for (int i = 0; i < KioskEventLog.Capacity + 10; i++)
        {
            _log.GameStarted(_kiosk);
        }

        Assert.AreEqual(0, await _service.SaveAsync(CancellationToken.None));

        _factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(_options));
        _log.GameEnded(_kiosk, 3);
        Assert.AreEqual(KioskEventKind.GameEnded, (await SavedAsync()).Single().Kind);
    }

    [TestMethod]
    [DataRow(5, KioskEventCause.Scheduled)]
    [DataRow(25, null)]
    [DataRow(-5, null)]
    public async Task APcThatRestartsAtItsSetTime_WasScheduled(int minutesAfter, KioskEventCause? expected)
    {
        _log.Restarted(_kiosk, new KioskRestart(Now.AddMinutes(minutesAfter), true, null));

        Assert.AreEqual(expected, (await SavedAsync()).Single().Cause);
    }

    [TestMethod]
    public async Task TheFirstConnectionJustAfterTheServerStarts_IsTheServersDoing()
    {
        _log.Connected(_kiosk, null, "1.0.57");
        _clock.Advance(TimeSpan.FromMinutes(1));
        _log.Connected(_kiosk, "1.0.57", "1.0.57");
        await _stopping.CancelAsync();
        _clock.Advance(TimeSpan.FromMinutes(1));
        _log.Disconnected(_kiosk);

        CollectionAssert.AreEqual(
            new (KioskEventKind, KioskEventCause?)[]
            {
                (KioskEventKind.Connected, KioskEventCause.ServerRestarted), (KioskEventKind.Connected, null), (KioskEventKind.Disconnected, KioskEventCause.ServerRestarted)
            },
            (await SavedAsync()).Select(x => (x.Kind, x.Cause)).ToArray());
    }

    [TestMethod]
    public async Task ACameraThatKeepsFailingToStart_IsLostOnce()
    {
        // Spaced out, so they come back in order.
        void Lost(string camera) { _clock.Advance(TimeSpan.FromSeconds(1)); _log.CameraLost(_kiosk, camera); }
        void Back(string camera) { _clock.Advance(TimeSpan.FromSeconds(1)); _log.CameraBack(_kiosk, camera); }

        // The first picture since the server started is noted: the camera may have been lost before that.
        Back("A");
        Back("A");
        Lost("A");
        Lost("A");
        Back("B");
        Back("A");
        Back("A");

        // After the kiosk has been away, whether the camera works is news again.
        Lost("A");
        _log.Connected(_kiosk, null, null);
        Lost("A");

        CollectionAssert.AreEqual(
            new[] { KioskEventKind.CameraBack, KioskEventKind.CameraLost, KioskEventKind.CameraBack, KioskEventKind.CameraLost, KioskEventKind.CameraLost },
            (await SavedAsync()).Select(x => x.Kind).Where(x => x != KioskEventKind.Connected).ToArray());
    }

    [TestMethod]
    public async Task ShowsAreFollowed_AndWhatIsLeftIsSavedOnTheWayOut()
    {
        Guid show = Guid.NewGuid();
        await _service.StartAsync(CancellationToken.None);
        _shows.Raise(x => x.OnProgramStarted += null, _kiosk, 1, show);
        await _service.StopAsync(CancellationToken.None);

        KioskEvent only = (await SavedAsync()).Single();
        Assert.AreEqual((KioskEventKind.ScreenStarted, 1, show), (only.Kind, only.DisplayIndex!.Value, only.ShowId!.Value));
    }

    [TestMethod]
    public async Task Purge_KeepsNinetyDays()
    {
        _log.GameStarted(_kiosk);
        _clock.Advance(TimeSpan.FromDays(2));
        _log.GameEnded(_kiosk, 2);
        await SavedAsync();

        Assert.AreEqual(1, await _service.PurgeAsync(Now.AddDays(91), CancellationToken.None));
        Assert.AreEqual(KioskEventKind.GameEnded, (await SavedAsync()).Single().Kind);
    }
}
