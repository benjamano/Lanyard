using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Parties;

[TestClass]
public class PartyAutoRoomServiceTests
{
    private const string One = "Party Room 1";
    private const string Two = "Party Room 2";
    private const string ActingUser = "acting-user";
    private static readonly DateOnly Day = RotaTime.Today(DateTime.UtcNow).AddDays(30);

    private DbContextOptions<ApplicationDbContext> _options = null!;
    private Location _location = null!;
    private Guid _laserRoom;

    [TestInitialize]
    public async Task SetUpAsync()
    {
        _options = SchedulingTestHelpers.GetInMemoryOptions();
        (_, _location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);

        await using ApplicationDbContext ctx = new(_options);
        PartyRoom two = new() { Id = Guid.NewGuid(), LocationId = _location.Id, Name = Two, SortOrder = 1 };
        ctx.PartyRooms.AddRange(new PartyRoom { Id = Guid.NewGuid(), LocationId = _location.Id, Name = One }, two);
        await ctx.SaveChangesAsync();
        _laserRoom = two.Id;
    }

    private static PartyRoomAssigner Assigner() => new(TimeProvider.System, NullLogger<PartyRoomAssigner>.Instance);

    private PartyAutoRoomService Service() => new(SchedulingTestHelpers.GetFactory(_options), Assigner(), TimeProvider.System, NullLogger<PartyAutoRoomService>.Instance);

    private async Task<AutoRooms> SaveAsync(bool on, bool includeBooked = false, string? words = PartyRoomRules.DefaultWords)
    {
        Result<AutoRooms> result = await Service().SaveAsync(SchedulingTestHelpers.AdminScope, _location.Id, new AutoRoomsInput(on, words, _laserRoom, includeBooked), ActingUser);
        Assert.IsTrue(result.IsSuccess, result.Error);

        return result.Data!;
    }

    private async Task<Guid> BookedAsync(string type, int hour, string? room = null, PartyRoomSource source = PartyRoomSource.NotChosen, PrivateHireKind? hire = null)
    {
        PartyBooking party = new()
        {
            Id = Guid.NewGuid(),
            CompanyId = _location.CompanyId,
            LocationId = _location.Id,
            PartyType = type,
            HireKind = hire,
            ChildName = "Lily",
            Room = room,
            RoomSource = source,
            StartUtc = RotaTime.ToUtc(Day, new TimeOnly(hour, 0)),
            EndUtc = RotaTime.ToUtc(Day, new TimeOnly(hour + 2, 0)),
            CreateDate = DateTime.UtcNow.AddDays(-1)
        };
        await using ApplicationDbContext ctx = new(_options);
        ctx.PartyBookings.Add(party);
        await ctx.SaveChangesAsync();

        return party.Id;
    }

    private async Task<string?> RoomAsync(Guid id)
    {
        await using ApplicationDbContext ctx = new(_options);

        return (await ctx.PartyBookings.AsNoTracking().SingleAsync(x => x.Id == id)).Room;
    }

    private async Task<Guid> BookNowAsync(string type, int hour)
    {
        PartyBookingService bookings = new(SchedulingTestHelpers.GetFactory(_options), roomAssigner: Assigner());
        Result<PartyBooking> saved = await bookings.SaveBookingAsync(SchedulingTestHelpers.AdminScope, new PartyBooking
        {
            CompanyId = _location.CompanyId,
            LocationId = _location.Id,
            StartUtc = RotaTime.ToUtc(Day, new TimeOnly(hour, 0)),
            EndUtc = RotaTime.ToUtc(Day, new TimeOnly(hour + 2, 0)),
            PartyType = type,
            ChildName = "Max",
            ContactName = "Sam Parent",
            ContactPhone = "07700 900123",
            ExpectedChildren = 10
        }, ActingUser);
        Assert.IsTrue(saved.IsSuccess, saved.Error);

        return saved.Data!.Id;
    }

    [TestMethod]
    public async Task Get_IsOffToStartWith_WithTheUsualWords()
    {
        AutoRooms rooms = (await Service().GetAsync(SchedulingTestHelpers.AdminScope, _location.Id)).Data!;

        Assert.IsFalse(rooms.IsOn);
        Assert.AreEqual("laser, lazer, shoot", rooms.LaserWords);
        Assert.IsNull(rooms.LaserRoomId);
        Assert.IsFalse(rooms.LaserRoomRemoved);
    }

    [TestMethod]
    public async Task Preview_SaysWhereTheyWouldGo_AndMatchesWhatSwitchingOnDoes()
    {
        Guid laser = await BookedAsync("Laser + Play", 10);
        Guid slide = await BookedAsync("Shoot & Slide", 11);
        Guid play = await BookedAsync("Play", 10);
        Guid chosen = await BookedAsync("Play", 15, Two, PartyRoomSource.Person);
        await BookedAsync("", 18, hire: PrivateHireKind.LaserTagAndPlay);

        AutoRoomsPreview preview = (await Service().PreviewAsync(SchedulingTestHelpers.AdminScope, _location.Id, PartyRoomRules.DefaultWords, _laserRoom)).Data!;

        CollectionAssert.AreEqual(new[] { new AutoRoomCount(One, 1), new AutoRoomCount(Two, 1) }, preview.Rooms);
        Assert.AreEqual(play, preview.NoRoom.Single().Id, "the whole-venue hire doesn't need one");
        Assert.IsNull(await RoomAsync(laser), "only a preview");

        AutoRooms on = await SaveAsync(on: true, includeBooked: true);

        Assert.AreEqual(Two, await RoomAsync(laser));
        Assert.AreEqual(One, await RoomAsync(slide));
        Assert.AreEqual(Two, await RoomAsync(chosen));
        Assert.IsTrue(on.CoversBooked);
        Assert.AreEqual(play, on.NeedRoom.Single().Id);
    }

    [TestMethod]
    public async Task NewBookingsOnly_NeverPlacesTheOlderOnesLater()
    {
        Guid older = await BookedAsync("Laser + Play", 10);
        Guid leftWithout = await BookedAsync("Play", 10, source: PartyRoomSource.Automatic);

        AutoRooms on = await SaveAsync(on: true);
        Assert.IsFalse(on.CoversBooked);
        Assert.AreEqual(0, on.NeedRoom.Count);

        Guid added = await BookNowAsync("Laser + Play", 14);
        await SaveAsync(on: true, words: "laser");

        Assert.AreEqual(Two, await RoomAsync(added));
        Assert.IsNull(await RoomAsync(older));
        Assert.IsNull(await RoomAsync(leftWithout));
    }

    [TestMethod]
    public async Task ChangingTheWords_PlacesThemAgain()
    {
        Guid party = await BookedAsync("Quasar", 10);
        await SaveAsync(on: true, includeBooked: true);
        Assert.AreEqual(One, await RoomAsync(party));

        await SaveAsync(on: true, words: " quasar ,, laser");

        Assert.AreEqual(Two, await RoomAsync(party));
        Assert.AreEqual("quasar, laser", (await Service().GetAsync(SchedulingTestHelpers.AdminScope, _location.Id)).Data!.LaserWords);
    }

    [TestMethod]
    public async Task SwitchingOff_LeavesRoomsAndKeepsTheSetting()
    {
        Guid party = await BookedAsync("Laser + Play", 10);
        await SaveAsync(on: true, includeBooked: true, words: "laser");

        AutoRooms off = await SaveAsync(on: false, words: null);
        Guid added = await BookNowAsync("Laser + Play", 14);

        Assert.IsFalse(off.IsOn);
        Assert.AreEqual("laser", off.LaserWords);
        Assert.AreEqual(_laserRoom, off.LaserRoomId);
        Assert.AreEqual(Two, await RoomAsync(party));
        Assert.IsNull(await RoomAsync(added));
    }

    [TestMethod]
    public async Task ARemovedLaserRoom_IsReported()
    {
        await SaveAsync(on: true);

        await using (ApplicationDbContext ctx = new(_options))
        {
            (await ctx.PartyRooms.SingleAsync(x => x.Id == _laserRoom)).IsActive = false;
            await ctx.SaveChangesAsync();
        }

        AutoRooms rooms = (await Service().GetAsync(SchedulingTestHelpers.AdminScope, _location.Id)).Data!;

        Assert.IsTrue(rooms.LaserRoomRemoved);
        Assert.IsNull(rooms.LaserRoomId);
        Assert.AreEqual(Two, rooms.LaserRoomName);
    }

    [TestMethod]
    public async Task Save_NeedsAWordAndARoomFromThisLocation()
    {
        async Task FailsAsync(string? words, Guid? room, string message)
        {
            Result<AutoRooms> result = await Service().SaveAsync(SchedulingTestHelpers.AdminScope, _location.Id, new AutoRoomsInput(true, words, room), ActingUser);
            Assert.IsFalse(result.IsSuccess);
            StringAssert.Contains(result.Error, message);
        }

        await FailsAsync(" , ", _laserRoom, "at least one word");
        await FailsAsync("laser", null, "laser room");
        await FailsAsync("laser", Guid.NewGuid(), "laser room");
        await FailsAsync(new string('x', 201), _laserRoom, "200");
    }

    [TestMethod]
    public async Task AnotherLocationsManager_IsRefused()
    {
        LocationScopeCheck(await Service().GetAsync(SchedulingTestHelpers.ManagerScopeFor(new Location { Id = _location.Id + 1, CompanyId = _location.CompanyId, Name = "Other" }), _location.Id));
        LocationScopeCheck(await Service().PreviewAsync(SchedulingTestHelpers.ManagerScopeFor(new Location { Id = _location.Id + 1, CompanyId = _location.CompanyId, Name = "Other" }), _location.Id, "laser", _laserRoom));
        LocationScopeCheck(await Service().SaveAsync(SchedulingTestHelpers.ManagerScopeFor(new Location { Id = _location.Id + 1, CompanyId = _location.CompanyId, Name = "Other" }), _location.Id, new AutoRoomsInput(true, "laser", _laserRoom), ActingUser));
    }

    private static void LocationScopeCheck<T>(Result<T> result) => Assert.AreEqual("You can only change party settings for your own location.", result.Error);
}
