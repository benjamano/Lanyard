using Lanyard.Application.Services;
using Lanyard.Application.Services.LaserGuns;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.GameResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Lanyard.Tests.Services.LaserGuns;

/// <summary>
/// Company 1 has two venues, company 2 has one. Gun 4 has a different name at each, so a name from
/// the wrong place shows.
/// </summary>
internal sealed class GunNameTestData
{
    public const int CompanyId = 1;
    public const int OtherCompanyId = 2;
    public const int Riverside = 10;
    public const int Harbour = 11;
    public const int Elsewhere = 20;

    public DbContextOptions<ApplicationDbContext> Options { get; } = new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options;

    public Guid RiversideKiosk { get; } = Guid.NewGuid();
    public Guid HarbourKiosk { get; } = Guid.NewGuid();

    /// <summary>In company 1, which has two venues, so nobody can say which it's at.</summary>
    public Guid UnplacedKiosk { get; } = Guid.NewGuid();

    /// <summary>In company 2, whose only venue it must be at.</summary>
    public Guid OtherCompanyKiosk { get; } = Guid.NewGuid();

    public static async Task<GunNameTestData> CreateAsync()
    {
        GunNameTestData data = new();

        await using ApplicationDbContext ctx = data.CreateContext();
        ctx.Locations.AddRange(
            new Location { Id = Riverside, CompanyId = CompanyId, Name = "Riverside", IsActive = true },
            new Location { Id = Harbour, CompanyId = CompanyId, Name = "Harbour", IsActive = true },
            new Location { Id = Elsewhere, CompanyId = OtherCompanyId, Name = "Elsewhere", IsActive = true },
            new Location { Id = 21, CompanyId = OtherCompanyId, Name = "Closed", IsActive = false });
        ctx.Clients.AddRange(
            new Client { Id = data.RiversideKiosk, CompanyId = CompanyId, Name = "Riverside", LocationId = Riverside },
            new Client { Id = data.HarbourKiosk, CompanyId = CompanyId, Name = "Harbour", LocationId = Harbour },
            new Client { Id = data.UnplacedKiosk, CompanyId = CompanyId, Name = "Unplaced" },
            new Client { Id = data.OtherCompanyKiosk, CompanyId = OtherCompanyId, Name = "Other" });
        ctx.LaserGuns.AddRange(
            Gun(CompanyId, Riverside, 4, "Viper"),
            Gun(CompanyId, Harbour, 4, "Cobra"),
            Gun(OtherCompanyId, Elsewhere, 4, "Ghost"));
        await ctx.SaveChangesAsync();

        return data;
    }

    public static LaserGun Gun(int companyId, int locationId, int number, string name, bool isActive = true) =>
        new() { Id = Guid.NewGuid(), CompanyId = companyId, LocationId = locationId, GunNumber = number, Name = name, IsActive = isActive };

    public static GameResult Game(int companyId, Guid clientId, DateTime playedAtUtc, params GameResultPlayerScore[] scores) =>
        new() { Id = Guid.NewGuid(), CompanyId = companyId, ClientId = clientId, PlayedAtUtc = playedAtUtc, DurationSeconds = 600, PlayerScores = [.. scores] };

    public ApplicationDbContext CreateContext() => new(Options);

    public async Task AddAsync(params object[] rows)
    {
        await using ApplicationDbContext ctx = CreateContext();
        ctx.AddRange(rows);
        await ctx.SaveChangesAsync();
    }

    public async Task RenameAsync(int locationId, int number, string name)
    {
        await using ApplicationDbContext ctx = CreateContext();
        (await ctx.LaserGuns.FirstAsync(x => x.LocationId == locationId && x.GunNumber == number)).Name = name;
        await ctx.SaveChangesAsync();
    }

    public Mock<ISystemDbContextFactory> SystemFactory()
    {
        Mock<ISystemDbContextFactory> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(CreateContext);
        return factory;
    }

    public LiveGunNames Live(TimeProvider? time = null) => new(SystemFactory().Object, time ?? TimeProvider.System, NullLogger<LiveGunNames>.Instance);

    public GunNameService Service(ILiveGunNames? live = null, IHallOfFameCache? hallOfFame = null)
    {
        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(CreateContext);
        return new GunNameService(factory.Object, live ?? NoGunNames.Instance, hallOfFame ?? HallOfFameTestCache.Create(), NullLogger<GunNameService>.Instance);
    }
}
