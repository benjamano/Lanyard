using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Clients;
using Lanyard.Application.Services.Tenancy;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Clients;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Postgres;

[TestClass]
[TestCategory(PostgresTestDatabase.Category)]
public class PostgresKioskTimelineTests
{
    private static readonly DateTime Noon = new(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public async Task APeriod_KnowsWhatWasAlreadyGoingOn()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync(db.Options);
        Guid show = Guid.NewGuid();

        await f.ChangeAsync(ctx =>
        {
            ctx.ProjectionPrograms.Add(new ProjectionProgram { Id = show, CompanyId = f.Company.Id, Name = "Party welcome" });

            void Add(double hours, KioskEventKind kind, int? screen = null) => ctx.KioskEvents.Add(new KioskEvent
            {
                Id = Guid.NewGuid(), CompanyId = f.Company.Id, ClientId = f.KioskId, AtUtc = Noon.AddHours(hours), Kind = kind, DisplayIndex = screen, ShowId = screen is null ? null : show
            });

            Add(-100, KioskEventKind.ScreenStarted, 0);
            Add(-90, KioskEventKind.ScreenStarted, 1);
            Add(-50, KioskEventKind.Disconnected);
            Add(50, KioskEventKind.Connected);
            Add(50.1, KioskEventKind.ScreenStarted, 0);
            return Task.CompletedTask;
        });

        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(x => x.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(db.Options));
        Mock<ISecurityService> security = new();
        security.Setup(x => x.IsCurrentUserInRoleAsync("Admin")).ReturnsAsync(true);
        KioskTimelineService service = new(
            factory.Object, Mock.Of<ITenantContext>(x => x.CompanyId == f.Company.Id), security.Object, TimeProvider.System, NullLogger<KioskTimelineService>.Instance);

        // Offline all day, since long before it and until long after.
        Result<KioskTimeline> during = await service.GetAsync(f.KioskId, Noon, Noon.AddHours(1), problemsOnly: true);
        Assert.IsTrue(during.IsSuccess, during.Error);
        KioskTimelineEntry offline = during.Data!.Entries.Single();
        Assert.AreEqual((KioskTimelineKind.Offline, Noon.AddHours(-50), Noon.AddHours(50)), (offline.Kind, offline.AtUtc, offline.UntilUtc!.Value));
        Assert.AreEqual(Noon.AddHours(-100), during.Data.KeptSinceUtc);

        // The same show starting again days later isn't a change.
        Result<KioskTimeline> back = await service.GetAsync(f.KioskId, Noon.AddHours(49), Noon.AddHours(52));
        Assert.IsTrue(back.IsSuccess, back.Error);
        Assert.AreEqual(KioskTimelineKind.Offline, back.Data!.Entries.Single().Kind);

        // Lost and back again long either side of the hour being asked about, and a show that was stopped days before it started again.
        await f.ChangeAsync(ctx =>
        {
            void Add(double hours, KioskEventKind kind, int? screen = null) => ctx.KioskEvents.Add(new KioskEvent
            {
                Id = Guid.NewGuid(), CompanyId = f.Company.Id, ClientId = f.KioskId, AtUtc = Noon.AddHours(hours), Kind = kind, DisplayIndex = screen, ShowId = screen is null ? null : show
            });

            Add(100, KioskEventKind.CameraLost);
            Add(110, KioskEventKind.ScreenStopped, 0);
            Add(150, KioskEventKind.ScreenStarted, 0);
            Add(200, KioskEventKind.CameraBack);
            return Task.CompletedTask;
        });

        Result<KioskTimeline> later = await service.GetAsync(f.KioskId, Noon.AddHours(149), Noon.AddHours(151));
        CollectionAssert.AreEqual(new[] { "Camera dropped", "Screen 1 changed to “Party welcome”" }, later.Data!.Entries.Select(x => x.What).ToArray());
        Assert.AreEqual("Back after 4 days", later.Data.Entries[0].Detail);

        // An agent's "until" includes its whole last minute.
        Assert.IsTrue((await service.GetAsync(f.KioskId, Noon, Noon.AddDays(7).AddMinutes(1).AddTicks(-1))).IsSuccess);
        Assert.IsFalse((await service.GetAsync(f.KioskId, Noon, Noon.AddDays(8))).IsSuccess);

        security.Setup(x => x.IsCurrentUserInRoleAsync("Admin")).ReturnsAsync(false);
        Assert.IsFalse((await service.GetAsync(f.KioskId, Noon, Noon.AddHours(1))).IsSuccess);
    }
}
