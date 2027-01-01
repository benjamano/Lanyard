using Lanyard.Application.Services.Health;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Health;

[TestClass]
public class SiteHealthServiceTests
{
    private static readonly DateTime Now = new(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);

    // Counts how often the database is asked, and can be made to fail or hang.
    private sealed class Database(DbContextOptions<ApplicationDbContext> options) : ISystemDbContextFactory
    {
        public int Asked;
        public bool Down { get; set; }
        public TaskCompletionSource? Hold { get; set; }

        public ApplicationDbContext CreateDbContext() => new(options);

        public async Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Asked);

            if (Hold is not null)
            {
                await Hold.Task;
            }

            return Down ? throw new InvalidOperationException("Host=secret refused the connection") : new ApplicationDbContext(options);
        }
    }

    private static (SiteHealthService Service, Database Database, TestClock Clock, DbContextOptions<ApplicationDbContext> Options) Build(bool requireRealCompany = true)
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        Database database = new(options);
        TestClock clock = new(Now);
        SiteHealthService service = new(database, Microsoft.Extensions.Options.Options.Create(new SiteHealthOptions { RequireRealCompany = requireRealCompany }),
            clock, NullLogger<SiteHealthService>.Instance);

        return (service, database, clock, options);
    }

    private static async Task SeedAsync(DbContextOptions<ApplicationDbContext> options, string userId = "someone",
        bool companyActive = true, bool locationActive = true, bool isDemo = false)
    {
        await using ApplicationDbContext ctx = new(options);
        Company company = new() { Name = "Venue", IsActive = companyActive, IsDemo = isDemo };
        ctx.Companies.Add(company);
        await ctx.SaveChangesAsync();
        Location location = new() { CompanyId = company.Id, Name = "Here", IsActive = locationActive };
        ctx.Locations.Add(location);
        await ctx.SaveChangesAsync();
        ctx.UserLocationMemberships.Add(new UserLocationMembership { UserId = userId, LocationId = location.Id });
        await ctx.SaveChangesAsync();
    }

    [TestMethod]
    public async Task IsHealthy_WithACompanySomeoneWorksAt()
    {
        var (service, _, _, options) = Build();
        await SeedAsync(options);

        Assert.IsTrue(await service.IsHealthyAsync());
    }

    // What an empty database holds after start-up: the company and admin that Lanyard makes itself.
    [TestMethod]
    [DataRow(ApplicationDbContext.SeedAdminUserId, true, true, false, DisplayName = "Only the admin Lanyard made")]
    [DataRow(ApplicationDbContext.SystemDeletedUserPlaceholderId, true, true, false, DisplayName = "Only the deleted-user placeholder")]
    [DataRow("someone", false, true, false, DisplayName = "The company is closed")]
    [DataRow("someone", true, false, false, DisplayName = "The location is closed")]
    [DataRow("someone", true, true, true, DisplayName = "Only the demo company")]
    public async Task IsNotHealthy_WithoutARealCompany(string userId, bool companyActive, bool locationActive, bool isDemo)
    {
        var (service, _, _, options) = Build();
        await SeedAsync(options, userId, companyActive, locationActive, isDemo);

        Assert.IsFalse(await service.IsHealthyAsync());
    }

    [TestMethod]
    public async Task ANewInstall_IsHealthy_UnlessARealCompanyIsRequired()
    {
        Assert.IsFalse(await Build(requireRealCompany: true).Service.IsHealthyAsync());
        Assert.IsTrue(await Build(requireRealCompany: false).Service.IsHealthyAsync());
    }

    [TestMethod]
    public async Task IsNotHealthy_WhenTheDatabaseIsDown_EvenWithoutTheSetting()
    {
        var (service, database, _, _) = Build(requireRealCompany: false);
        database.Down = true;

        Assert.IsFalse(await service.IsHealthyAsync());
    }

    [TestMethod]
    public async Task IsNotHealthy_WhenTheDatabaseNeverAnswers()
    {
        var (service, database, _, _) = Build(requireRealCompany: false);
        database.Hold = new TaskCompletionSource();
        service.Timeout = TimeSpan.FromMilliseconds(50);

        Assert.IsFalse(await service.IsHealthyAsync().WaitAsync(TimeSpan.FromSeconds(20)));
    }

    [TestMethod]
    public async Task TheAnswerIsKeptForHalfAMinute_ThenAskedAgain()
    {
        var (service, database, clock, options) = Build();
        await SeedAsync(options);

        Assert.IsTrue(await service.IsHealthyAsync());
        database.Down = true;
        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.IsTrue(await service.IsHealthyAsync());
        Assert.AreEqual(1, database.Asked);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.IsFalse(await service.IsHealthyAsync());

        // A bad answer is kept too, and it recovers by itself.
        database.Down = false;
        Assert.IsFalse(await service.IsHealthyAsync());
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.IsTrue(await service.IsHealthyAsync());
        Assert.AreEqual(3, database.Asked);
    }

    [TestMethod]
    public async Task ManyVisitorsAtOnce_ShareOneCheck()
    {
        var (service, database, _, options) = Build();
        await SeedAsync(options);
        database.Hold = new TaskCompletionSource();

        Task<bool>[] visitors = [.. Enumerable.Range(0, 50).Select(_ => service.IsHealthyAsync())];
        database.Hold.SetResult();

        Assert.IsTrue((await Task.WhenAll(visitors)).All(x => x));
        Assert.AreEqual(1, database.Asked);
    }

    // Railway restarts an app whose check keeps failing, which wouldn't mend the database.
    [TestMethod]
    public async Task HasStarted_StaysTrue_WhenTheDatabaseGoesDownLater()
    {
        var (service, database, clock, options) = Build();
        database.Down = true;
        Assert.IsFalse(await service.HasStartedAsync());

        database.Down = false;
        await SeedAsync(options);
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.IsTrue(await service.HasStartedAsync());

        database.Down = true;
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.IsTrue(await service.HasStartedAsync());
        Assert.IsFalse(await service.IsHealthyAsync());
    }
}
