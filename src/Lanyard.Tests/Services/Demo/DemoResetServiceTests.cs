using Lanyard.Application.Services;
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
    private HallOfFameCache _hallOfFameCache = null!;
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
        _hallOfFameCache = new HallOfFameCache(new MemoryCache(new MemoryCacheOptions()), NullLogger<HallOfFameCache>.Instance);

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
        _hallOfFameCache,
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

    // Puts one of everything the Parties and Checklists pages can save at a location, the way a
    // visitor would leave it.
    private static async Task AddPartyAndChecklistAsync(ApplicationDbContext ctx, int companyId, int locationId, string userId, string name)
    {
        StaffPosition position = new() { Id = Guid.NewGuid(), CompanyId = companyId, Name = name, IsActive = true };
        ctx.StaffPositions.Add(position);

        ctx.PartyBookings.Add(new PartyBooking
        {
            Id = Guid.NewGuid(),
            CompanyId = companyId,
            LocationId = locationId,
            StartUtc = new DateTime(2027, 3, 6, 11, 0, 0, DateTimeKind.Utc),
            EndUtc = new DateTime(2027, 3, 6, 13, 0, 0, DateTimeKind.Utc),
            ChildName = name,
            ContactName = name,
            ContactPhone = "07700 900000",
            ExpectedChildren = 10,
            PartyHostUserId = userId,
        });
        PartyLocationSettings? settings = await ctx.PartyLocationSettings.SingleOrDefaultAsync(x => x.LocationId == locationId);
        if (settings is null)
        {
            settings = new PartyLocationSettings { Id = Guid.NewGuid(), LocationId = locationId };
            ctx.PartyLocationSettings.Add(settings);
        }
        settings.DefaultLengthMinutes = 45;
        ctx.PartyMenuItems.Add(new PartyMenuItem { Id = Guid.NewGuid(), LocationId = locationId, Name = name });
        ctx.PartyDocumentTemplates.Add(new PartyDocumentTemplate { Id = Guid.NewGuid(), CompanyId = companyId });
        ctx.BookingImportSettings.Add(new BookingImportSettings { Id = Guid.NewGuid(), CompanyId = companyId, LocationId = locationId });
        ctx.BookingImportRuns.Add(new BookingImportRun { Id = Guid.NewGuid(), CompanyId = companyId, LocationId = locationId });

        Checklist checklist = new() { Id = Guid.NewGuid(), CompanyId = companyId, LocationId = locationId, Name = name, StaffPositionId = position.Id };
        ChecklistTask task = new() { Id = Guid.NewGuid(), ChecklistId = checklist.Id, Title = name };
        checklist.Tasks.Add(task);
        ctx.Checklists.Add(checklist);

        ChecklistRun run = new() { Id = Guid.NewGuid(), CompanyId = companyId, LocationId = locationId, ChecklistId = checklist.Id, Name = name, VenueDate = new DateOnly(2027, 3, 1) };
        ChecklistRunItem item = new() { Id = Guid.NewGuid(), RunId = run.Id, TaskId = task.Id, Title = name };
        item.Completions.Add(new ChecklistCompletion { Id = Guid.NewGuid(), RunItemId = item.Id, UserId = userId, Method = ChecklistCompletionMethod.Phone });
        run.Items.Add(item);
        ctx.ChecklistRuns.Add(run);

        await ctx.SaveChangesAsync();
    }

    // How many rows a company has in each party and checklist table, and how many of the ones
    // AddPartyAndChecklistAsync added are still there.
    private async Task<int[]> PartyAndChecklistRowsAsync(int companyId, string name)
    {
        await using ApplicationDbContext ctx = new(_options, new FixedTenantProvider(companyId));

        return
        [
            await ctx.PartyBookings.CountAsync(x => x.ChildName == name),
            await ctx.PartyLocationSettings.CountAsync(x => x.DefaultLengthMinutes == 45),
            await ctx.PartyMenuItems.CountAsync(x => x.Name == name),
            await ctx.PartyDocumentTemplates.CountAsync(),
            await ctx.BookingImportSettings.CountAsync(),
            await ctx.BookingImportRuns.CountAsync(),
            await ctx.Checklists.CountAsync(x => x.Name == name),
            await ctx.ChecklistTasks.CountAsync(x => x.Title == name),
            await ctx.ChecklistRuns.CountAsync(x => x.Name == name),
            await ctx.ChecklistRunItems.CountAsync(x => x.Title == name),
            await ctx.ChecklistCompletions.CountAsync(x => x.RunItem!.Title == name),
        ];
    }

    // A checklist points at a position and a location, and a party at a location, so one left
    // behind also stops the reset deleting those. The visitor's here is at a location they added.
    [TestMethod]
    public async Task Reset_RemovesVisitorsPartiesAndChecklists_AndLeavesARealCompanysAlone()
    {
        DemoResetService service = BuildService();
        Assert.IsTrue((await service.ResetAsync()).IsSuccess);
        int demoId = await DemoCompanyIdAsync();

        await using (ApplicationDbContext ctx = new(_options))
        {
            Location added = new() { CompanyId = demoId, Name = "Added by a visitor", IsActive = true };
            ctx.Locations.Add(added);
            Company demo = await ctx.Companies.SingleAsync(x => x.Id == demoId);
            demo.ShowPartyNamesOnScreens = true;
            demo.SpeakPartyNamesAloud = true;
            demo.SeasonalThemeSetting = SeasonalThemeSetting.Off;
            await ctx.SaveChangesAsync();

            await AddPartyAndChecklistAsync(ctx, demoId, added.Id, DemoAccounts.StaffUserId, "Visitor");
            await AddPartyAndChecklistAsync(ctx, ApplicationDbContext.SeedPlay2DayCompanyId, ApplicationDbContext.SeedIpswichLocationId, ApplicationDbContext.SeedAdminUserId, "Real");
        }

        Result<bool> result = await service.ResetAsync();
        Assert.IsTrue(result.IsSuccess, result.Error);

        CollectionAssert.AreEqual(new int[11], await PartyAndChecklistRowsAsync(demoId, "Visitor"));
        CollectionAssert.AreEqual(Enumerable.Repeat(1, 11).ToArray(), await PartyAndChecklistRowsAsync(ApplicationDbContext.SeedPlay2DayCompanyId, "Real"));

        await using (ApplicationDbContext ctx = new(_options))
        {
            Assert.AreEqual(2, await ctx.Locations.CountAsync(x => x.CompanyId == demoId));

            Company demo = await ctx.Companies.SingleAsync(x => x.Id == demoId);
            Assert.IsFalse(demo.ShowPartyNamesOnScreens);
            Assert.IsFalse(demo.SpeakPartyNamesAloud);
            Assert.AreEqual(SeasonalThemeSetting.Automatic, demo.SeasonalThemeSetting);
        }
    }

    // A voice preset can belong to one location, so one left behind at a location a visitor added
    // stops the reset deleting that location - and with it every reset after that.
    [TestMethod]
    public async Task Reset_RemovesVisitorsVoicePresets_AndLeavesARealCompanysAlone()
    {
        DemoResetService service = BuildService();
        Assert.IsTrue((await service.ResetAsync()).IsSuccess);
        int demoId = await DemoCompanyIdAsync();

        await using (ApplicationDbContext ctx = new(_options))
        {
            Location added = new() { CompanyId = demoId, Name = "Added by a visitor", IsActive = true };
            ctx.Locations.Add(added);
            await ctx.SaveChangesAsync();

            ctx.VoicePresets.AddRange(
                new VoicePreset { CompanyId = demoId, Name = "At the added location", VoiceId = "test-voice", LocationId = added.Id, CreateDate = DateTime.UtcNow },
                new VoicePreset { CompanyId = demoId, Name = "Deleted by the visitor", VoiceId = "test-voice", LocationId = added.Id, CreateDate = DateTime.UtcNow, DeleteDate = DateTime.UtcNow },
                new VoicePreset { CompanyId = demoId, Name = "Every location", VoiceId = "test-voice", CreateDate = DateTime.UtcNow },
                new VoicePreset { CompanyId = ApplicationDbContext.SeedPlay2DayCompanyId, Name = "Real", VoiceId = "test-voice", LocationId = ApplicationDbContext.SeedIpswichLocationId, CreateDate = DateTime.UtcNow });
            await ctx.SaveChangesAsync();
        }

        Result<bool> result = await service.ResetAsync();
        Assert.IsTrue(result.IsSuccess, result.Error);

        await using (ApplicationDbContext ctx = new(_options))
        {
            Assert.AreEqual("Real", (await ctx.VoicePresets.SingleAsync()).Name);
            Assert.AreEqual(2, await ctx.Locations.CountAsync(x => x.CompanyId == demoId));
        }
    }

    // The demo opens on Home, which shows today's parties, so whatever day it is reset there has
    // to be one at Riverside. They also have to be parties the booking form would accept: inside
    // opening hours, no room booked twice at once, and hosted by someone who is in.
    [TestMethod]
    public async Task Reset_OnEachDayOfAWeek_SeedsPartiesThatMakeSense()
    {
        TestClock clock = new(new DateTime(2027, 3, 1, 3, 0, 0, DateTimeKind.Utc)); // a Monday
        DemoResetService service = BuildService(clock: clock);

        for (int day = 0; day < 7; day++)
        {
            Assert.IsTrue((await service.ResetAsync()).IsSuccess);

            DateOnly today = RotaTime.Today(clock.UtcNow);
            await using ApplicationDbContext demo = new(_options, new FixedTenantProvider(await DemoCompanyIdAsync()));

            List<PartyBooking> booked = await demo.PartyBookings.Include(x => x.Location).Where(x => x.Status == PartyBookingStatus.Booked).ToListAsync();
            List<LocationOpeningHours> hours = await demo.LocationOpeningHours.ToListAsync();
            List<Shift> shifts = await demo.Shifts.Where(x => x.UserId != null).ToListAsync();

            for (int ahead = 0; ahead < 7; ahead++)
            {
                DateOnly date = today.AddDays(ahead);
                Assert.IsTrue(booked.Any(x => x.Location!.Name == "Riverside" && RotaTime.LocalDate(x.StartUtc) == date), $"Reset on {today}: no party at Riverside on {date}.");
            }

            foreach (PartyBooking party in booked)
            {
                string which = $"Reset on {today}: {party.DisplayName} at {party.StartUtc:u}";
                DateOnly date = RotaTime.LocalDate(party.StartUtc);
                LocationOpeningHours open = hours.Single(x => x.LocationId == party.LocationId && x.DayOfWeek == date.DayOfWeek);

                Assert.IsTrue(party.StartUtc >= RotaTime.ToUtc(date, open.OpensAt) && party.EndUtc <= RotaTime.ToUtc(date, open.ClosesAt), $"{which} is outside opening hours.");
                Assert.IsTrue(party.EatTimeUtc is null || (party.EatTimeUtc > party.StartUtc && party.EatTimeUtc < party.EndUtc), $"{which} eats outside the party.");
                Assert.IsTrue(party.LaserTagTimeUtc is null || (party.LaserTagTimeUtc >= party.StartUtc && party.LaserTagTimeUtc < party.EndUtc), $"{which} plays outside the party.");
                Assert.IsTrue(party.HireKind is null || (party.LaserTagTimeUtc is null && party.EatTimeUtc is null), $"{which} is a hire with a party's times.");
                Assert.IsTrue(party.DepositPaidUtc is null || party.DepositPaidUtc <= clock.UtcNow, $"{which} was paid for in the future.");
                Assert.IsTrue(party.BalancePaidUtc is null || party.BalancePaidUtc <= clock.UtcNow, $"{which} was paid for in the future.");
                Assert.IsFalse(booked.Any(x => x.Id != party.Id && x.LocationId == party.LocationId && x.Room == party.Room && x.StartUtc < party.EndUtc && x.EndUtc > party.StartUtc), $"{which} shares its room.");
                Assert.IsTrue(party.PartyHostUserId is null || shifts.Any(x => x.UserId == party.PartyHostUserId && x.LocationId == party.LocationId && x.StartUtc <= party.StartUtc && x.EndUtc >= party.EndUtc), $"{which} has a host who isn't in.");
            }

            clock.Advance(TimeSpan.FromDays(1));
        }
    }

    // Each day since the sample checklists were "set up" has a run, or the app would make one
    // itself and show it as missed. Today has none: nobody has started it at 4am.
    [TestMethod]
    public async Task FirstReset_SeedsChecklistsWithAHistory()
    {
        TestClock clock = new(new DateTime(2027, 3, 3, 4, 0, 0, DateTimeKind.Utc));
        Assert.IsTrue((await BuildService(clock: clock).ResetAsync()).IsSuccess);

        DateOnly today = RotaTime.Today(clock.UtcNow);
        await using ApplicationDbContext demo = new(_options, new FixedTenantProvider(await DemoCompanyIdAsync()));

        List<Checklist> checklists = await demo.Checklists.Include(x => x.Tasks).ToListAsync();
        List<ChecklistRun> runs = await demo.ChecklistRuns.Include(x => x.Items).ThenInclude(x => x.Completions).ToListAsync();

        Assert.IsTrue(checklists.Count > 0);

        foreach (Checklist checklist in checklists)
        {
            List<ChecklistRun> own = [.. runs.Where(x => x.ChecklistId == checklist.Id).OrderBy(x => x.VenueDate)];
            DateOnly first = RotaTime.LocalDate(checklist.CreateDate);

            CollectionAssert.AreEqual(Enumerable.Range(0, today.DayNumber - first.DayNumber).Select(first.AddDays).ToList(), own.Select(x => x.VenueDate).ToList(), checklist.Name);
            Assert.IsTrue(own.All(x => x.Items.Count == checklist.Tasks.Count), checklist.Name);
        }

        Assert.IsTrue(runs.SelectMany(x => x.Items).SelectMany(x => x.Completions).All(x => x.CompletedUtc <= clock.UtcNow));

        // Mostly done, with something for a manager to notice.
        int missed = runs.Count(x => x.Items.Any(i => i.Completions.Count == 0));
        Assert.AreEqual(1, missed);
    }

    [TestMethod]
    public async Task Reset_ClearsTheDemoCompanysCachedBrandingAndFeatures()
    {
        // The seeder writes the company row and deletes its feature settings directly, so the reset
        // itself has to clear what CompanyLocationService and CompanyFeatureService have cached.
        DemoResetService service = BuildService();
        Assert.IsTrue((await service.ResetAsync()).IsSuccess);
        int demoId = await DemoCompanyIdAsync();

        CompanyLocationService companies = new(SchedulingTestHelpers.GetFactory(_options), _cache, _hallOfFameCache);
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
    public async Task Reset_InvalidatesTheDemoCompanysHallOfFame()
    {
        List<int> changed = [];
        _hallOfFameCache.Changed += changed.Add;

        Result<bool> result = await BuildService().ResetAsync();

        Assert.IsTrue(result.IsSuccess, result.Error);

        // The wipe and reseed replace every demo game, so open leaderboards must reload.
        CollectionAssert.AreEqual(new List<int> { await DemoCompanyIdAsync() }, changed);
    }

    [TestMethod]
    public async Task AResetThatFailsPartWay_StillInvalidatesTheHallOfFame()
    {
        await BuildService().ResetAsync();
        List<int> changed = [];
        _hallOfFameCache.Changed += changed.Add;

        // The old games have gone by the time the seeding fails.
        await using (ApplicationDbContext ctx = new(_options))
        {
            await ctx.Database.ExecuteSqlRawAsync("CREATE TRIGGER no_new_games BEFORE INSERT ON GameResults BEGIN SELECT RAISE(ABORT, 'no'); END");
        }

        Result<bool> result = await BuildService().ResetAsync();

        Assert.IsFalse(result.IsSuccess);
        CollectionAssert.AreEqual(new List<int> { await DemoCompanyIdAsync() }, changed);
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
