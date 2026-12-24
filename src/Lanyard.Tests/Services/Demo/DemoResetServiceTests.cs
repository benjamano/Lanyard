using Lanyard.Application.Services.Demo;
using Lanyard.Application.Services.Features;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Notifications;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Demo;

// The nightly demo reset against a real relational database (SQLite: EF InMemory can't run
// ExecuteDelete, and SQLite enforces the foreign keys the wipe has to respect). The thing that
// matters most: it must never touch a real company's rows.
[TestClass]
public class DemoResetServiceTests
{
    private SqliteConnection _connection = null!;
    private DbContextOptions<ApplicationDbContext> _options = null!;
    private ServiceProvider _provider = null!;
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "Lanyard.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    [TestInitialize]
    public async Task Setup()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        await _connection.OpenAsync();

        _options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options;

        await using (ApplicationDbContext ctx = new(_options))
        {
            await ctx.Database.EnsureCreatedAsync();
        }

        ServiceCollection services = new();
        services.AddSingleton(_options);
        services.AddScoped(sp => new ApplicationDbContext(sp.GetRequiredService<DbContextOptions<ApplicationDbContext>>()));
        services.AddDataProtection();
        services.AddLogging();
        services.AddIdentityCore<UserProfile>(o => o.Password.RequireNonAlphanumeric = false)
            .AddRoles<ApplicationRole>()
            .AddEntityFrameworkStores<ApplicationDbContext>()
            .AddDefaultTokenProviders();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IHostEnvironment>(new TestHostEnvironment());
        _provider = services.BuildServiceProvider();

        // Play2Day, its locations, the seed admin and the standard roles - a real customer's data
        // for the reset to leave alone.
        await DatabaseSeeder.SeedAsync(_provider);

        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.Songs.Add(new Song { Id = Guid.NewGuid(), Name = "Real song", AlbumName = "Real", FilePath = "real.mp3", CompanyId = ApplicationDbContext.SeedPlay2DayCompanyId, IsActive = true });
            ctx.Announcements.Add(new Announcement { Id = Guid.NewGuid(), CompanyId = ApplicationDbContext.SeedPlay2DayCompanyId, LocationId = ApplicationDbContext.SeedIpswichLocationId, Title = "Real announcement", Body = "Real", IsActive = true });
            ctx.LocationOpeningHours.Add(new LocationOpeningHours { LocationId = ApplicationDbContext.SeedIpswichLocationId, DayOfWeek = DayOfWeek.Monday, OpensAt = new TimeOnly(9, 0), ClosesAt = new TimeOnly(17, 0), IsActive = true });
            await ctx.SaveChangesAsync();
        }
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await _provider.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private DemoResetService BuildService(bool enabled = true, TimeProvider? clock = null) => new(
        _options,
        _provider.GetRequiredService<IServiceScopeFactory>(),
        Options.Create(new DemoOptions { Enabled = enabled }),
        new DemoDirectory(new SystemDbContextFactory(_options), clock ?? TimeProvider.System),
        clock ?? TimeProvider.System,
        _cache,
        NullLogger<DemoResetService>.Instance);

    private async Task<int> DemoCompanyIdAsync()
    {
        await using ApplicationDbContext ctx = new(_options);
        return await ctx.Companies.Where(x => x.IsDemo).Select(x => x.Id).SingleAsync();
    }

    [TestMethod]
    public async Task FirstReset_CreatesAndFillsTheDemoCompany()
    {
        Result<bool> result = await BuildService().ResetAsync();

        Assert.IsTrue(result.IsSuccess, result.Error);

        int demoId = await DemoCompanyIdAsync();
        await using ApplicationDbContext demo = new(_options, new FixedTenantProvider(demoId));

        Assert.AreEqual(2, await demo.Locations.CountAsync(x => x.CompanyId == demoId));
        Assert.IsTrue(await demo.Shifts.AnyAsync(x => x.PublishedDateUtc != null && x.UserId == DemoAccounts.StaffUserId));
        Assert.IsTrue(await demo.Courses.AnyAsync());

        // Marshals need the marshalling course. Sam (whose pending pickup is a Marshal shift) has
        // passed it; the demo staff account hasn't, so it sees the open Marshal shift as blocked.
        StaffPositionRequiredCourse marshalTraining = await demo.StaffPositionRequiredCourses
            .Include(x => x.StaffPosition)
            .SingleAsync();
        Assert.AreEqual("Marshal", marshalTraining.StaffPosition!.Name);
        Assert.IsTrue(await demo.CourseAssignments.AnyAsync(x => x.CourseId == marshalTraining.CourseId && x.UserId == "lanyard-demo-sam" && x.CompletedDate != null));
        Assert.IsFalse(await demo.CourseAssignments.AnyAsync(x => x.CourseId == marshalTraining.CourseId && x.UserId == DemoAccounts.StaffUserId && x.CompletedDate != null));

        Assert.IsTrue(await demo.ChatMessages.AnyAsync());
        Assert.IsTrue(await demo.Dashboards.AnyAsync());

        // Every demo account opens on the standard Home, not a dashboard.
        Assert.IsFalse(await demo.AppSettings.AnyAsync(x => x.Key == "Dashboard.OrganisationDefaultDashboardId"));
        string[] loginUserIds = [.. DemoAccounts.LoginUserIds];
        Assert.IsFalse(await demo.Users.AnyAsync(x => loginUserIds.Contains(x.Id) && x.DefaultDashboardId != null));

        foreach (string userId in DemoAccounts.LoginUserIds)
        {
            Assert.IsTrue(await demo.UserLocationMemberships.AnyAsync(m => m.UserId == userId && m.Location!.CompanyId == demoId), userId);
        }

        Assert.IsNotNull(await BuildService().GetLastResetUtcAsync());
    }

    private ShiftClaimService RequestsAsTheDemo(int demoId, TimeProvider clock)
    {
        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(x => x.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ApplicationDbContext(_options, new FixedTenantProvider(demoId)));

        return new(factory.Object, Mock.Of<INotificationDispatcher>(), Mock.Of<IShiftClaimEventBus>(), clock, NullLogger<ShiftClaimService>.Instance);
    }

    // What stops the one request waiting on Shift requests from being approved, as the demo's
    // manager is shown it: null when nothing does.
    private async Task<string?> WhatStopsSamsRequestAsync(int demoId, TimeProvider clock)
    {
        await using ApplicationDbContext demo = new(_options, new FixedTenantProvider(demoId));

        int locationId = await demo.ShiftClaims
            .Where(x => x.Kind == ShiftClaimKind.Pickup && x.Status == ShiftClaimStatus.Pending)
            .Select(x => x.Shift!.LocationId)
            .SingleAsync();

        Result<ShiftClaimReview> review = await RequestsAsTheDemo(demoId, clock).GetReviewAsync(
            new LocationScope(IsAdmin: false, locationId, demoId, null, IsManager: true), locationId, DemoAccounts.ManagerUserId);

        Assert.IsTrue(review.IsSuccess, review.Error);

        ClaimReviewItem request = review.Data!.Pickups.SelectMany(x => x.Claims).Single();

        Assert.AreEqual("lanyard-demo-sam", request.Claim.UserId);

        return request.Problem;
    }

    // What stops the Staff account asking for the open marshal shift once it has done the course
    // the shift sends it to: null when nothing does.
    private async Task<string?> WhatStopsTheStaffAccountOnceTrainedAsync(int demoId, TimeProvider clock)
    {
        ShiftClaimService requests = RequestsAsTheDemo(demoId, clock);

        // What the Staff account sees under Open shifts: the one marshal shift, with the course
        // it needs.
        Result<ShiftMarketplace> before = await requests.GetMarketplaceAsync(DemoAccounts.StaffUserId);

        Assert.IsTrue(before.IsSuccess, before.Error);

        OpenShiftView open = before.Data!.OpenShifts.Single();

        Assert.AreEqual("Marshal", open.Shift.StaffPosition!.Name);
        Assert.AreEqual("Laser Arena Marshalling", open.MissingTraining.Single().CourseName);

        // The visitor finishes the course.
        await using (ApplicationDbContext demo = new(_options, new FixedTenantProvider(demoId)))
        {
            Guid courseId = open.MissingTraining.Single().CourseId;
            CourseAssignment assignment = await demo.CourseAssignments.SingleAsync(x => x.UserId == DemoAccounts.StaffUserId && x.CourseId == courseId);

            assignment.CompletedDate = clock.GetUtcNow().UtcDateTime;
            await demo.SaveChangesAsync();
        }

        Result<ShiftMarketplace> after = await requests.GetMarketplaceAsync(DemoAccounts.StaffUserId);

        Assert.IsTrue(after.IsSuccess, after.Error);

        return after.Data!.OpenShifts.Single().NotEligibleReason;
    }

    // The one request waiting in Shift requests has to be one a visitor can approve. The open
    // shift Sam asked for must not overlap a shift Sam already has (or anything else that stops
    // them working it), or the page only offers to reject it.
    [TestMethod]
    public async Task FirstReset_SeedsAShiftRequestThatCanBeApproved()
    {
        Assert.IsTrue((await BuildService().ResetAsync()).IsSuccess);

        string? problem = await WhatStopsSamsRequestAsync(await DemoCompanyIdAsync(), TimeProvider.System);

        Assert.IsNull(problem, problem);
    }

    // The same open shift is the one the demo's Staff account is sent to the marshalling course
    // for. Once the visitor has done the course nothing else may stand in the way, so the shift
    // must not overlap one the Staff account already has that day.
    [TestMethod]
    public async Task FirstReset_SeedsAnOpenShiftTheStaffAccountCanAskForOnceTrained()
    {
        Assert.IsTrue((await BuildService().ResetAsync()).IsSuccess);

        string? reason = await WhatStopsTheStaffAccountOnceTrainedAsync(await DemoCompanyIdAsync(), TimeProvider.System);

        Assert.IsNull(reason, reason);
    }

    // Those two see only the day they are run on, and the seeder lays the rota out from the day
    // it runs. The demo is reset every night, so a reset on each day of a week has to leave both
    // true.
    [TestMethod]
    public async Task Reset_OnEachDayOfAWeek_LeavesTheOpenShiftFreeForBothDemoAccounts()
    {
        TestClock clock = new(new DateTime(2027, 3, 1, 12, 0, 0, DateTimeKind.Utc)); // a Monday
        DemoResetService service = BuildService(clock: clock);

        for (int day = 0; day < 7; day++)
        {
            Assert.IsTrue((await service.ResetAsync()).IsSuccess);

            int demoId = await DemoCompanyIdAsync();
            DayOfWeek on = clock.UtcNow.DayOfWeek;

            string? problem = await WhatStopsSamsRequestAsync(demoId, clock);
            Assert.IsNull(problem, $"Reset on a {on}, Sam's request: {problem}");

            string? reason = await WhatStopsTheStaffAccountOnceTrainedAsync(demoId, clock);
            Assert.IsNull(reason, $"Reset on a {on}, the Staff account: {reason}");

            clock.Advance(TimeSpan.FromDays(1));
        }
    }

    [TestMethod]
    public async Task Reset_PutsVisitorsChangesBack_AndNeverTouchesARealCompany()
    {
        DemoResetService service = BuildService();
        Assert.IsTrue((await service.ResetAsync()).IsSuccess);
        int demoId = await DemoCompanyIdAsync();

        int demoAnnouncementsAfterSeed;
        await using (ApplicationDbContext ctx = new(_options))
        {
            demoAnnouncementsAfterSeed = await ctx.Announcements.CountAsync(x => x.CompanyId == demoId);

            // What a visitor might do: rename the company, post, and invite someone.
            Company demo = await ctx.Companies.SingleAsync(x => x.Id == demoId);
            demo.Name = "Renamed by a visitor";
            int demoLocationId = await ctx.Locations.Where(x => x.CompanyId == demoId).Select(x => x.Id).FirstAsync();
            ctx.Announcements.Add(new Announcement { Id = Guid.NewGuid(), CompanyId = demoId, LocationId = demoLocationId, Title = "Visitor post", Body = "hi", IsActive = true });
            ctx.Users.Add(new UserProfile { Id = "visitor-made", UserName = "visitor", NormalizedUserName = "VISITOR", SecurityStamp = "x" });
            ctx.UserLocationMemberships.Add(new UserLocationMembership { UserId = "visitor-made", LocationId = demoLocationId });
            await ctx.SaveChangesAsync();
        }

        Result<bool> result = await service.ResetAsync();
        Assert.IsTrue(result.IsSuccess, result.Error);

        await using (ApplicationDbContext ctx = new(_options))
        {
            Assert.AreEqual(DemoSeeder.CompanyName, (await ctx.Companies.SingleAsync(x => x.Id == demoId)).Name);
            Assert.AreEqual(demoAnnouncementsAfterSeed, await ctx.Announcements.CountAsync(x => x.CompanyId == demoId));
            Assert.IsFalse(await ctx.Users.AnyAsync(x => x.Id == "visitor-made"));

            // Play2Day's rows, users and locations are exactly as they were.
            Assert.IsTrue(await ctx.Songs.AnyAsync(x => x.Name == "Real song" && x.CompanyId == ApplicationDbContext.SeedPlay2DayCompanyId));
            Assert.IsTrue(await ctx.Announcements.AnyAsync(x => x.Title == "Real announcement"));
            Assert.IsTrue(await ctx.Users.AnyAsync(x => x.Id == ApplicationDbContext.SeedAdminUserId));
            Assert.AreEqual(2, await ctx.Locations.CountAsync(x => x.CompanyId == ApplicationDbContext.SeedPlay2DayCompanyId));
            Assert.AreEqual("Play2Day", (await ctx.Companies.SingleAsync(x => x.Id == ApplicationDbContext.SeedPlay2DayCompanyId)).Name);
            Assert.AreEqual(1, await ctx.LocationOpeningHours.CountAsync(x => x.LocationId == ApplicationDbContext.SeedIpswichLocationId));

            // The demo's own hours (one window a day) are wiped and reseeded each time, not added again on top.
            List<int> demoLocationIds = await ctx.Locations.Where(x => x.CompanyId == demoId).Select(x => x.Id).ToListAsync();
            Assert.AreEqual(7 * demoLocationIds.Count, await ctx.LocationOpeningHours.CountAsync(x => demoLocationIds.Contains(x.LocationId)));
        }
    }

    [TestMethod]
    public async Task Reset_ClearsTheDemoCompanysCachedBrandingAndFeatures()
    {
        // The seeder writes the company row and deletes its feature settings directly, so the reset
        // itself has to clear what CompanyLocationService and CompanyFeatureService have cached.
        DemoResetService service = BuildService();
        Assert.IsTrue((await service.ResetAsync()).IsSuccess);
        int demoId = await DemoCompanyIdAsync();

        CompanyLocationService companies = new(SchedulingTestHelpers.GetFactory(_options), _cache);
        CompanyFeatureService features = new(
            SchedulingTestHelpers.GetFactory(_options),
            new Mock<ICurrentLocationContext>().Object,
            new Mock<AuthenticationStateProvider>().Object,
            _cache,
            TimeProvider.System,
            NullLogger<CompanyFeatureService>.Instance);

        // A visitor rebrands the demo and switches Training off; both answers get cached.
        await using (ApplicationDbContext ctx = new(_options))
        {
            Company demo = await ctx.Companies.SingleAsync(x => x.Id == demoId);
            demo.ThemeColorHex = "#00FF00";
            List<int> locationIds = await ctx.Locations.Where(x => x.CompanyId == demoId).Select(x => x.Id).ToListAsync();
            List<LocationFeatureSetting> trainingSettings = await ctx.LocationFeatureSettings
                .Where(x => locationIds.Contains(x.LocationId) && x.Feature == CompanyFeature.Training)
                .ToListAsync();
            foreach (LocationFeatureSetting setting in trainingSettings)
            {
                setting.IsEnabled = false;
            }
            await ctx.SaveChangesAsync();
        }

        Assert.AreEqual("#00FF00", (await companies.GetCompanyBrandingAsync(demoId)).Data!.ThemeColorHex);
        Assert.IsFalse(await features.IsEnabledForCompanyAsync(demoId, CompanyFeature.Training));

        Assert.IsTrue((await service.ResetAsync()).IsSuccess);

        Assert.AreEqual("#6D28D9", (await companies.GetCompanyBrandingAsync(demoId)).Data!.ThemeColorHex);
        Assert.IsTrue(await features.IsEnabledForCompanyAsync(demoId, CompanyFeature.Training));
    }

    [TestMethod]
    public async Task Reset_KeepsTheDemoLoginAccountsSoOpenSessionsSurvive()
    {
        DemoResetService service = BuildService();
        Assert.IsTrue((await service.ResetAsync()).IsSuccess);

        string? stampBefore;
        await using (ApplicationDbContext ctx = new(_options))
        {
            stampBefore = (await ctx.Users.SingleAsync(x => x.Id == DemoAccounts.StaffUserId)).SecurityStamp;
        }

        Assert.IsTrue((await service.ResetAsync()).IsSuccess);

        await using (ApplicationDbContext ctx = new(_options))
        {
            UserProfile staff = await ctx.Users.SingleAsync(x => x.Id == DemoAccounts.StaffUserId);

            // A changed security stamp would sign every visitor out at the next revalidation.
            Assert.AreEqual(stampBefore, staff.SecurityStamp);
            Assert.AreEqual(1, await ctx.Companies.CountAsync(x => x.IsDemo));
        }
    }

    [TestMethod]
    public async Task Reset_RefusesWhenTheDemoIsDisabled()
    {
        Result<bool> result = await BuildService(enabled: false).ResetAsync();

        Assert.IsFalse(result.IsSuccess);

        await using ApplicationDbContext ctx = new(_options);
        Assert.IsFalse(await ctx.Companies.AnyAsync(x => x.IsDemo));
    }

    [TestMethod]
    public void IsResetDue_FollowsTheDailyUkResetTime()
    {
        TimeOnly fourAm = new(4, 0);

        // 28 Sept 2026 is BST, so 04:00 UK is 03:00 UTC.
        DateTime beforeReset = new(2026, 9, 28, 2, 30, 0, DateTimeKind.Utc);
        DateTime afterReset = new(2026, 9, 28, 3, 5, 0, DateTimeKind.Utc);
        DateTime yesterdaysReset = new(2026, 9, 27, 3, 0, 0, DateTimeKind.Utc);
        DateTime todaysReset = new(2026, 9, 28, 3, 0, 30, DateTimeKind.Utc);

        Assert.IsTrue(DemoResetHostedService.IsResetDue(null, beforeReset, fourAm), "Never seeded - seed straight away.");
        Assert.IsFalse(DemoResetHostedService.IsResetDue(yesterdaysReset, beforeReset, fourAm), "Today's reset time hasn't come yet.");
        Assert.IsTrue(DemoResetHostedService.IsResetDue(yesterdaysReset, afterReset, fourAm), "Today's reset time has passed.");
        Assert.IsFalse(DemoResetHostedService.IsResetDue(todaysReset, afterReset, fourAm), "Already reset today.");
    }
}
