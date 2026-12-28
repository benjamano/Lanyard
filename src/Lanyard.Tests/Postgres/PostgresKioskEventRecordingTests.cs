using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Contracts;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Tests.Integration;
using Lanyard.Tests.VirtualKiosk;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Postgres;

// From a kiosk's own messages, through the running server, to what's kept.
[TestClass]
[TestCategory(PostgresTestDatabase.Category)]
public class PostgresKioskEventRecordingTests
{
    private readonly Guid _kiosk = Guid.NewGuid();
    private VirtualKioskServer _factory = null!;

    private HubConnection Connection(string token) => new HubConnectionBuilder()
        .WithUrl($"http://localhost:{_factory.Port}/websocket?{ClientConnectionQuery.ClientId}={_kiosk}&{ClientConnectionQuery.DmxBatch}=1", options =>
            options.AccessTokenProvider = () => Task.FromResult<string?>(token))
        .Build();

    private async Task<ApplicationDbContext> OpenAsync() =>
        await _factory.Services.GetRequiredService<ISystemDbContextFactory>().CreateDbContextAsync();

    private async Task<List<KioskEvent>> WaitForAsync(KioskEventKind kind)
    {
        for (int i = 0; i < 100; i++)
        {
            await using ApplicationDbContext ctx = await OpenAsync();
            List<KioskEvent> events = await ctx.KioskEvents.AsNoTracking().Where(x => x.ClientId == _kiosk).OrderBy(x => x.AtUtc).ToListAsync();

            if (events.Any(x => x.Kind == kind))
            {
                return events;
            }

            await Task.Delay(200);
        }

        throw new AssertFailedException($"{kind} was never kept.");
    }

    [TestMethod]
    public async Task AKiosksDay_IsKeptAsItHappens()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        using LineLog log = new(Path.Combine(Path.GetTempPath(), $"kiosk-events-{Guid.NewGuid():N}.log"));
        await using VirtualKioskServer server = VirtualKioskServer.Start(db, log);
        _factory = server;

        string token = await KioskTestSupport.RegisterKioskWithCredentialAsync(_factory, _kiosk, ApplicationDbContext.SeedPlay2DayCompanyId);
        DateTime started = DateTime.UtcNow.AddHours(-3);

        await using (HubConnection first = Connection(token))
        {
            await first.StartAsync();
            Assert.IsTrue(await first.InvokeAsync<bool>("ReportKioskHealth", new KioskHealthReportDTO { ProcessStartedUtc = started, MachineUptimeSeconds = 90000 }));

            foreach (GameStatus status in new[] { GameStatus.NotStarted, GameStatus.InGame, GameStatus.NotStarted })
            {
                await first.InvokeAsync("UpdateLaserGameStatus", new LaserGameStatusDTO { Status = status, PlayerScores = [new PlayerScoreDTO { GunId = 1 }, new PlayerScoreDTO { GunId = 2 }] });
            }
        }

        await WaitForAsync(KioskEventKind.Disconnected);

        // Reports closer together than a real kiosk's are ignored.
        DateTime lastHeard = DateTime.UtcNow.AddMinutes(-1);

        await using (ApplicationDbContext ctx = await OpenAsync())
        {
            (await ctx.ClientHealthSnapshots.SingleAsync(x => x.ClientId == _kiosk)).LastHeartbeatUtc = lastHeard;
            await ctx.SaveChangesAsync();
        }

        await using HubConnection second = Connection(token);
        await second.StartAsync();
        Assert.IsTrue(await second.InvokeAsync<bool>("ReportKioskHealth", new KioskHealthReportDTO
        {
            ProcessStartedUtc = lastHeard.AddSeconds(20), MachineUptimeSeconds = 90060, LastExit = KioskLastExit.Unexpected
        }));

        List<KioskEvent> events = await WaitForAsync(KioskEventKind.AppRestarted);

        Assert.IsTrue(events.All(x => x.CompanyId == ApplicationDbContext.SeedPlay2DayCompanyId));
        Assert.AreEqual(KioskEventCause.Unexpected, events.Single(x => x.Kind == KioskEventKind.AppRestarted).Cause);
        Assert.AreEqual(2, events.Single(x => x.Kind == KioskEventKind.GameEnded).GunCount);
        CollectionAssert.AreEqual(
            new[] { KioskEventKind.Connected, KioskEventKind.GameStarted, KioskEventKind.GameEnded, KioskEventKind.Disconnected, KioskEventKind.Connected },
            events.Where(x => x.Kind != KioskEventKind.AppRestarted).Select(x => x.Kind).ToArray());
    }
}
