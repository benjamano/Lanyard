using Lanyard.Application.Services;
using Lanyard.Application.Services.LaserGuns;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.GameResults;
using Lanyard.Tests.Services.LaserGuns;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Postgres;

// Gun names on Postgres: the queries behind the settings page and the Hall of Fame translate, one
// gun can't have two rows, and the table comes off again with everything else left as it was.
[TestClass]
[TestCategory(PostgresTestDatabase.Category)]
public class PostgresLaserGunTests
{
    private static async Task<(Guid KioskId, int CompanyId, int LocationId)> SeedAsync(PostgresTestDatabase db)
    {
        await using ApplicationDbContext ctx = db.CreateContext();
        DateTime now = DateTime.UtcNow;
        Company company = new() { Name = "Guns", IsActive = true, CreateDate = now, UpdateDate = now };
        ctx.Companies.Add(company);
        await ctx.SaveChangesAsync();

        Location location = new() { CompanyId = company.Id, Name = "Arena", IsActive = true, CreateDate = now, UpdateDate = now };
        ctx.Locations.Add(location);
        await ctx.SaveChangesAsync();

        Client kiosk = new() { Id = Guid.NewGuid(), Name = "Arena PC", CompanyId = company.Id, LocationId = location.Id, CreateDate = now };
        ctx.Clients.Add(kiosk);
        ctx.GameResults.Add(new GameResult
        {
            Id = Guid.NewGuid(),
            CompanyId = company.Id,
            ClientId = kiosk.Id,
            PlayedAtUtc = now,
            DurationSeconds = 600,
            PlayerScores = [new GameResultPlayerScore { Id = Guid.NewGuid(), GunId = 4, Score = 300, Accuracy = 50 }]
        });
        await ctx.SaveChangesAsync();

        return (kiosk.Id, company.Id, location.Id);
    }

    [TestMethod]
    public async Task NamingAGunThatHasPlayed_ShowsInTheHallOfFame()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        (Guid kioskId, int companyId, _) = await SeedAsync(db);
        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(db.CreateContext);
        GunNameService service = new(factory.Object, NoGunNames.Instance, HallOfFameTestCache.Create(), NullLogger<GunNameService>.Instance);

        GunNameSheet sheet = (await service.GetForKioskAsync(kioskId)).Data!;
        Assert.AreEqual(4, sheet.Guns.Single().Number);
        Assert.IsTrue((await service.SaveAsync(kioskId, sheet, sheet.With(4, "Viper"))).IsSuccess);

        var top = (await new GameResultService(factory.Object, new SystemDbContextFactory(db.Options), HallOfFameTestCache.Create(), TimeProvider.System, NullLogger<GameResultService>.Instance).GetTopScoresAsync(HallOfFamePeriod.AllTime, 5, null, companyId)).Data!;
        Assert.AreEqual("Viper", top.Single().PlayerName);
    }

    [TestMethod]
    public async Task OneGun_CantHaveTwoRows()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        (_, int companyId, int locationId) = await SeedAsync(db);
        await using ApplicationDbContext ctx = db.CreateContext();
        ctx.LaserGuns.AddRange(GunNameTestData.Gun(companyId, locationId, 4, "Viper"), GunNameTestData.Gun(companyId, locationId, 4, "Cobra", isActive: false));

        await Assert.ThrowsExactlyAsync<DbUpdateException>(() => ctx.SaveChangesAsync());
    }

    [TestMethod]
    public async Task TheTable_CanBeTakenOffAndPutBack_WithTheGamesLeftAlone()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        (_, int companyId, int locationId) = await SeedAsync(db);
        await using ApplicationDbContext ctx = db.CreateContext();
        ctx.LaserGuns.Add(GunNameTestData.Gun(companyId, locationId, 4, "Viper"));
        await ctx.SaveChangesAsync();

        List<string> all = [.. ctx.Database.GetMigrations()];
        int index = all.FindIndex(x => x.EndsWith("_AddLaserGuns", StringComparison.Ordinal));
        IMigrator migrator = ctx.GetService<IMigrator>();

        await migrator.MigrateAsync(all[index - 1]);
        Assert.AreEqual(1, await ctx.GameResults.CountAsync(x => x.CompanyId == companyId));

        await migrator.MigrateAsync();
        Assert.AreEqual(0, await ctx.LaserGuns.CountAsync());
    }
}
