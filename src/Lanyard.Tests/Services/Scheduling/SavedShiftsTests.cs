using System.Security.Claims;
using Lanyard.API.Controllers;
using Lanyard.Application.Services.Features;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Scheduling;

// The shifts the phone app saves for offline viewing: the same six-week window as My Shifts, already
// formatted in venue time, never the notes, and only ever the signed-in person's own.
[TestClass]
public class SavedShiftsTests
{
    // 1 Dec 2026, 10:00 UK (GMT, so the same in UTC).
    private static readonly Guid SoonerId = Guid.NewGuid();
    private static readonly Guid LaterId = Guid.NewGuid();

    private static readonly DateTime Now = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    private static Shift MakeShift(Guid id, DateTime startUtc, double hours, string? notes = null) => new()
    {
        Id = id,
        UserId = "u1",
        CreateByUserId = "manager",
        LocationId = 1,
        Location = new Location { Id = 1, CompanyId = 1, Name = "Play2Day" },
        StaffPosition = new StaffPosition { CompanyId = 1, Name = "Bar" },
        StartUtc = startUtc,
        EndUtc = startUtc.AddHours(hours),
        BreakMinutes = 30,
        Notes = notes,
        IsActive = true,
        PublishedDateUtc = Now.AddDays(-3),
    };

    [TestMethod]
    public void Window_StartsAtTheStartOfTodayAndRunsSixWeeks()
    {
        (DateTime from, DateTime to) = SavedShifts.Window(Now);

        Assert.AreEqual(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), from);
        Assert.AreEqual(new DateTime(2027, 1, 12, 0, 0, 0, DateTimeKind.Utc), to);
    }

    [TestMethod]
    public void Window_UsesVenueTime_InSummer()
    {
        // 23:30 UTC on 30 June is 00:30 on 1 July in the UK, so "today" is 1 July (BST, UTC+1).
        (DateTime from, _) = SavedShifts.Window(new DateTime(2026, 6, 30, 23, 30, 0, DateTimeKind.Utc));

        Assert.AreEqual(new DateTime(2026, 6, 30, 23, 0, 0, DateTimeKind.Utc), from);
    }

    [TestMethod]
    public void Build_OrdersByStartAndFormatsInVenueTime()
    {
        Shift later = MakeShift(LaterId, new DateTime(2026, 12, 5, 17, 0, 0, DateTimeKind.Utc), 5);
        Shift sooner = MakeShift(SoonerId, new DateTime(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc), 8);

        SavedShiftsSnapshot snapshot = SavedShifts.Build([later, sooner], Now);

        CollectionAssert.AreEqual(new[] { SoonerId, LaterId }, snapshot.Shifts.Select(s => s.Id).ToArray());
        SavedShift first = snapshot.Shifts[0];
        Assert.AreEqual("2026-12-02", first.Date);
        Assert.AreEqual("Wednesday 2 December", first.DayLabel);
        Assert.AreEqual("Bar", first.Position);
        Assert.AreEqual("Play2Day", first.Location);
        Assert.AreEqual(30, first.BreakMinutes);
        Assert.AreEqual(SavedShifts.WeeksAhead, snapshot.WeeksAhead);
        Assert.AreEqual(Now, snapshot.FetchedUtc);
        StringAssert.Contains(first.TimeRange, "09:00");
    }

    [TestMethod]
    public void Build_NeverIncludesNotes()
    {
        Shift shift = MakeShift(Guid.NewGuid(), Now.AddDays(1), 4, notes: "Private note about a medical appointment");

        SavedShiftsSnapshot snapshot = SavedShifts.Build([shift], Now);

        string json = System.Text.Json.JsonSerializer.Serialize(snapshot);
        Assert.IsFalse(json.Contains("medical", StringComparison.OrdinalIgnoreCase));
    }

    // ---- the endpoint

    private Mock<IRotaService> _rota = null!;
    private Mock<ICurrentLocationContext> _location = null!;
    private Mock<ICompanyFeatureService> _features = null!;
    private Mock<UserManager<UserProfile>> _users = null!;

    [TestInitialize]
    public void Setup()
    {
        _rota = new Mock<IRotaService>();
        _rota.Setup(x => x.GetShiftsForUserAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()))
            .ReturnsAsync(Result<List<Shift>>.Ok([MakeShift(Guid.NewGuid(), Now.AddDays(1), 4)]));

        _location = new Mock<ICurrentLocationContext>();
        _location.Setup(x => x.GetScopeAsync(It.IsAny<ClaimsPrincipal>()))
            .ReturnsAsync(Result<LocationScope>.Ok(new LocationScope(false, 1, 1, "Play2Day")));

        _features = new Mock<ICompanyFeatureService>();
        _features.Setup(x => x.IsEnabledForLocationAsync(1, CompanyFeature.StaffScheduling)).ReturnsAsync(true);

        _users = new Mock<UserManager<UserProfile>>(Mock.Of<IUserStore<UserProfile>>(), null!, null!, null!, null!, null!, null!, null!, null!);
        _users.Setup(x => x.GetUserId(It.IsAny<ClaimsPrincipal>())).Returns("u1");
    }

    private MobileController Controller() => new(_rota.Object, _location.Object, _features.Object, _users.Object,
        new FixedClock(Now), NullLogger<MobileController>.Instance)
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
    };

    [TestMethod]
    public async Task MyShifts_LoadsTheCallersOwnShiftsForTheWindow()
    {
        MobileController controller = Controller();

        IActionResult result = await controller.GetMyShifts();

        SavedShiftsSnapshot snapshot = (SavedShiftsSnapshot)((OkObjectResult)result).Value!;
        Assert.AreEqual(1, snapshot.Shifts.Count);
        (DateTime from, DateTime to) = SavedShifts.Window(Now);
        _rota.Verify(x => x.GetShiftsForUserAsync("u1", from, to), Times.Once);
        Assert.AreEqual("no-store", controller.Response.Headers.CacheControl.ToString());
    }

    [TestMethod]
    public async Task MyShifts_RotaOffAtTheirLocation_IsNotFound()
    {
        _features.Setup(x => x.IsEnabledForLocationAsync(1, CompanyFeature.StaffScheduling)).ReturnsAsync(false);

        IActionResult result = await Controller().GetMyShifts();

        Assert.IsInstanceOfType<NotFoundResult>(result);
        _rota.Verify(x => x.GetShiftsForUserAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()), Times.Never);
    }

    [TestMethod]
    public async Task MyShifts_Admin_SkipsTheFeatureCheck()
    {
        _location.Setup(x => x.GetScopeAsync(It.IsAny<ClaimsPrincipal>()))
            .ReturnsAsync(Result<LocationScope>.Ok(new LocationScope(true, null, 1, null)));

        IActionResult result = await Controller().GetMyShifts();

        Assert.IsInstanceOfType<OkObjectResult>(result);
    }

    [TestMethod]
    public async Task MyShifts_NoUser_IsUnauthorized()
    {
        _users.Setup(x => x.GetUserId(It.IsAny<ClaimsPrincipal>())).Returns((string?)null);

        IActionResult result = await Controller().GetMyShifts();

        Assert.IsInstanceOfType<UnauthorizedResult>(result);
    }

    private sealed class FixedClock(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow);
    }
}
