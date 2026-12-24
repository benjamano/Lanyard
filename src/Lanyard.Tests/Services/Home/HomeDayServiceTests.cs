using System.Reflection;
using Lanyard.Application.Services.Checklists;
using Lanyard.Application.Services.Features;
using Lanyard.Application.Services.Home;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Tenancy;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Checklists;
using Lanyard.Infrastructure.DTO.Home;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Lanyard.Tests.Services.Home;

[TestClass]
public class HomeDayServiceTests
{
    private static readonly DateOnly _day = new(2027, 1, 16);

    private readonly DbContextOptions<ApplicationDbContext> _options = SchedulingTestHelpers.GetInMemoryOptions();

    private static DateTime At(int hour, int day = 0) => RotaTime.StartOfDayUtc(_day.AddDays(day)).AddHours(hour);

    private HomeDayService Service(Location location, CompanyFeature? off = null, DateTime? now = null)
    {
        Mock<ICompanyFeatureService> features = new();
        features.Setup(x => x.IsEnabledForLocationAsync(It.IsAny<int>(), It.IsAny<CompanyFeature>()))
            .ReturnsAsync((int _, CompanyFeature feature) => feature != off);

        Mock<IChecklistRunService> checklists = new();
        checklists.Setup(x => x.GetDayBoardAsync(It.IsAny<LocationScope>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateOnly>()))
            .ReturnsAsync(Result<ChecklistDayView>.Fail("None"));

        Mock<TimeProvider> clock = new();
        clock.Setup(x => x.GetUtcNow()).Returns(new DateTimeOffset(now ?? At(13)));

        // The company of the session, which is what has to match - not anything in the scope.
        Mock<ITenantContext> tenant = new();
        tenant.Setup(x => x.CompanyId).Returns(location.CompanyId);

        return new HomeDayService(SchedulingTestHelpers.GetFactory(_options), features.Object, checklists.Object,
            tenant.Object,
            new MemoryCache(new MemoryCacheOptions()), clock.Object, NullLogger<HomeDayService>.Instance);
    }

    private async Task<Shift> AddShiftAsync(Location location, string? userId, DateTime start, DateTime end, bool published = true, Action<Shift>? change = null)
    {
        await using ApplicationDbContext ctx = new(_options);

        Shift shift = new()
        {
            Id = Guid.NewGuid(),
            LocationId = location.Id,
            UserId = userId,
            StartUtc = start,
            EndUtc = end,
            CreateByUserId = "manager",
            PublishedDateUtc = published ? At(9, -3) : null,
            PublishedStartUtc = published ? start : null,
            PublishedEndUtc = published ? end : null
        };
        change?.Invoke(shift);
        ctx.Shifts.Add(shift);
        await ctx.SaveChangesAsync();

        return shift;
    }

    [TestMethod]
    public async Task GetDay_RefusesStaff_AndManagersOfAnotherLocation()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        (_, Location other) = await SchedulingTestHelpers.SeedCompanyAsync(_options, "Other", "Leeds");

        Assert.IsFalse((await Service(location).GetDayAsync(SchedulingTestHelpers.StaffScopeFor(location), "u", location.Id)).IsSuccess);
        Assert.IsFalse((await Service(location).GetDayAsync(SchedulingTestHelpers.ManagerScopeFor(other), "u", location.Id)).IsSuccess);
        Assert.IsTrue((await Service(location).GetDayAsync(SchedulingTestHelpers.ManagerScopeFor(location), "u", location.Id)).IsSuccess);
    }

    [TestMethod]
    public async Task GetDay_ShowsWhatStaffWereTold_NotUnpublishedChanges()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        UserProfile grace = await SchedulingTestHelpers.SeedUserAsync(_options, location, "Grace");

        await AddShiftAsync(location, grace.Id, At(13), At(20), change: x => x.StartUtc = At(16));
        await AddShiftAsync(location, grace.Id, At(9), At(11), published: false);
        await AddShiftAsync(location, null, At(14), At(18));

        HomeBoard board = (await Service(location).GetDayAsync(SchedulingTestHelpers.ManagerScopeFor(location), "u", location.Id)).Data!.Today;

        Assert.AreEqual(At(13), board.Shifts.Single().StartUtc);
        Assert.AreEqual(At(14), board.Gaps.Single().StartUtc);
    }

    [TestMethod]
    public async Task GetDay_ChecksClockInsOnlyWhereThereIsATerminal()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        UserProfile grace = await SchedulingTestHelpers.SeedUserAsync(_options, location, "Grace");
        await AddShiftAsync(location, grace.Id, At(12), At(20));
        LocationScope scope = SchedulingTestHelpers.ManagerScopeFor(location);

        Assert.IsNull((await Service(location).GetDayAsync(scope, "u", location.Id)).Data!.Today.LateAfterMinutes);

        await SchedulingTestHelpers.SeedTerminalAsync(_options, location);
        HomeBoard board = (await Service(location).GetDayAsync(scope, "u", location.Id)).Data!.Today;
        Assert.AreEqual(15, board.LateAfterMinutes);
        Assert.IsFalse(board.Shifts.Single().HasClockedIn);

        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.TimeEntries.Add(new TimeEntry { Id = Guid.NewGuid(), UserId = grace.Id, LocationId = location.Id, ClockInUtc = At(12).AddMinutes(-4) });
            await ctx.SaveChangesAsync();
        }

        Assert.IsTrue((await Service(location).GetDayAsync(scope, "u", location.Id)).Data!.Today.Shifts.Single().HasClockedIn);
    }

    [TestMethod]
    public async Task GetDay_ClosedWithNothingOn_LoadsTheNextOpenDay()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        UserProfile grace = await SchedulingTestHelpers.SeedUserAsync(_options, location, "Grace");
        await AddShiftAsync(location, grace.Id, At(10, 1), At(18, 1));

        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.LocationOpeningHours.Add(new LocationOpeningHours { LocationId = location.Id, DayOfWeek = DayOfWeek.Sunday, OpensAt = new(10, 0), ClosesAt = new(18, 0), IsActive = true });
            await ctx.SaveChangesAsync();
        }

        HomeDay day = (await Service(location).GetDayAsync(SchedulingTestHelpers.ManagerScopeFor(location), "u", location.Id)).Data!;

        Assert.IsTrue(day.Today.IsEmpty);
        Assert.AreEqual(_day.AddDays(1), day.NextOpenDay!.Date);
        Assert.AreEqual(1, day.NextOpenDay.Shifts.Count);
        Assert.IsNull(day.Setup);
    }

    [TestMethod]
    public async Task GetDay_OffersSetUpOnlyUntilSomethingHasBeenPublished()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        LocationScope scope = SchedulingTestHelpers.ManagerScopeFor(location);

        Assert.AreEqual(new HomeSetup(false, false, false), (await Service(location).GetDayAsync(scope, "u", location.Id)).Data!.Setup);

        await AddShiftAsync(location, null, At(10, -30), At(18, -30));

        Assert.IsNull((await Service(location).GetDayAsync(scope, "u", location.Id)).Data!.Setup);
    }

    [TestMethod]
    public async Task GetDay_LeavesOutTheRotaWhereItIsSwitchedOff()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        await AddShiftAsync(location, null, At(10), At(18));

        HomeDay day = (await Service(location, off: CompanyFeature.StaffScheduling).GetDayAsync(SchedulingTestHelpers.ManagerScopeFor(location), "u", location.Id)).Data!;

        Assert.IsTrue(day.Today.IsEmpty);
        Assert.IsNull(day.Setup);
    }

    [TestMethod]
    public async Task GetColleagues_AreOnlyPublishedOverlappingShiftsAtTheSameLocation()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        (_, Location elsewhere) = await SchedulingTestHelpers.SeedCompanyAsync(_options, "Other", "Leeds");
        UserProfile ellie = await SchedulingTestHelpers.SeedUserAsync(_options, location, "Ellie");
        UserProfile callum = await SchedulingTestHelpers.SeedUserAsync(_options, location, "Callum");
        UserProfile grace = await SchedulingTestHelpers.SeedUserAsync(_options, location, "Grace");

        Shift mine = await AddShiftAsync(location, ellie.Id, At(14), At(20));
        await AddShiftAsync(location, callum.Id, At(12), At(15));
        await AddShiftAsync(location, grace.Id, At(10), At(14));
        await AddShiftAsync(location, grace.Id, At(16), At(20), published: false);
        await AddShiftAsync(location, null, At(14), At(20));
        await AddShiftAsync(elsewhere, grace.Id, At(14), At(20));

        List<HomeColleague> colleagues = (await Service(location).GetColleaguesAsync(ellie.Id, mine.Id)).Data!;

        Assert.AreEqual("Callum Tester", colleagues.Single().Name);
    }

    [TestMethod]
    public async Task GetColleagues_NeedsAShiftOfYourOwn()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        UserProfile callum = await SchedulingTestHelpers.SeedUserAsync(_options, location, "Callum");
        Shift theirs = await AddShiftAsync(location, callum.Id, At(12), At(15));

        Assert.IsFalse((await Service(location).GetColleaguesAsync("someone-else", theirs.Id)).IsSuccess);
    }

    // All staff see this. Positions, notes, hours, contact details and the like stay out of it.
    [TestMethod]
    public void HomeColleague_CarriesOnlyANameAndTimes()
    {
        string[] expected = ["EndUtc", "FirstName", "LastName", "Name", "StartUtc"];

        CollectionAssert.AreEqual(expected, typeof(HomeColleague).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(x => x.Name).Order().ToArray());
    }

    [TestMethod]
    public async Task GetLocations_IsForAdminsOnly()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);

        Assert.IsFalse((await Service(location).GetLocationsAsync(SchedulingTestHelpers.ManagerScopeFor(location))).IsSuccess);
        Assert.AreEqual(1, (await Service(location).GetLocationsAsync(SchedulingTestHelpers.AdminScope)).Data!.Count);
    }

    [TestMethod]
    [DataRow(2, 0, 0, DisplayName = "Until closing time")]
    [DataRow(0, 0, 0, DisplayName = "Until the last shift ends, once it has closed")]
    [DataRow(2, 3, 1, DisplayName = "Then the new day")]
    public async Task GetDay_AfterMidnight_StaysOnTheOldDayUntilItIsOver(int closes, int hour, int expectedDay)
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        UserProfile grace = await SchedulingTestHelpers.SeedUserAsync(_options, location, "Grace");
        await AddShiftAsync(location, grace.Id, At(18), At(26));

        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.LocationOpeningHours.Add(new LocationOpeningHours { LocationId = location.Id, DayOfWeek = DayOfWeek.Saturday, OpensAt = new(10, 0), ClosesAt = new(closes, 0), IsActive = true });
            await ctx.SaveChangesAsync();
        }

        HomeDay day = (await Service(location, now: At(hour, 1).AddMinutes(30)).GetDayAsync(SchedulingTestHelpers.ManagerScopeFor(location), "u", location.Id)).Data!;

        Assert.AreEqual(_day.AddDays(expectedDay), day.Today.Date);
        Assert.AreEqual(expectedDay == 0 ? 1 : 0, day.Today.Shifts.Count);
    }

    [TestMethod]
    public async Task AnAdmin_NeverSeesAnotherCompanysLocations()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        (_, Location other) = await SchedulingTestHelpers.SeedCompanyAsync(_options, "Other", "Leeds");

        // An Admin whose own location has gone has no company in their scope at all.
        LocationScope scope = SchedulingTestHelpers.AdminScope with { LocationId = null, CompanyId = null };

        Assert.IsFalse((await Service(location).GetDayAsync(scope, "u", other.Id)).IsSuccess);
        Assert.IsTrue((await Service(location).GetDayAsync(scope, "u", location.Id)).IsSuccess);
        Assert.AreEqual(location.Id, (await Service(location).GetLocationsAsync(scope)).Data!.Single().Id);
    }
}
