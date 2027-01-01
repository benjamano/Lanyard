using Lanyard.Application.Services;
using Lanyard.Application.Services.Features;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Parties;
using Lanyard.Application.Services.VideoStreaming;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Parties;

[TestClass]
public class PartyDayServiceTests
{
    private const string Host = "party-host";

    // A Saturday in winter, so venue time and UTC are the same.
    private static readonly DateTime Noon = new(2027, 1, 16, 12, 0, 0, DateTimeKind.Utc);

    private DbContextOptions<ApplicationDbContext> _options = SchedulingTestHelpers.GetInMemoryOptions();
    private readonly TestClock _clock = new(Noon);
    private readonly PartyDayEventBus _events = new();
    private bool _switchedOn = true;

    private PartyDayService Service()
    {
        Mock<ICompanyFeatureService> features = new();
        features.Setup(x => x.IsEnabledForLocationAsync(It.IsAny<int>(), CompanyFeature.Parties)).ReturnsAsync(() => _switchedOn);

        Mock<IVideoStreamTokenService> tokens = new();
        tokens.Setup(x => x.ValidateViewerToken(It.IsAny<Guid>(), "good")).Returns(true);

        return new PartyDayService(SchedulingTestHelpers.GetFactory(_options), features.Object, _events, new KioskPlaceService(SchedulingTestHelpers.GetFactory(_options), tokens.Object), _clock, NullLogger<PartyDayService>.Instance);
    }

    private async Task<PartyBooking> AddPartyAsync(Location location, DateTime startUtc, Action<PartyBooking>? change = null)
    {
        PartyBooking party = new()
        {
            Id = Guid.NewGuid(),
            CompanyId = location.CompanyId,
            LocationId = location.Id,
            StartUtc = startUtc,
            EndUtc = startUtc.AddHours(2),
            EatTimeUtc = startUtc.AddMinutes(75),
            ChildName = "Ava",
            ChildAgeTurning = 7,
            ContactName = "Sam Parent",
            ContactPhone = "07700 900123",
            ExpectedChildren = 12,
            TotalPrice = 200m,
            CreateDate = startUtc.AddDays(-20),
            CreateByUserId = "manager"
        };
        change?.Invoke(party);

        await using ApplicationDbContext ctx = new(_options);
        ctx.PartyBookings.Add(party);
        await ctx.SaveChangesAsync();

        return party;
    }

    private static T Ok<T>(Result<T> result)
    {
        Assert.IsTrue(result.IsSuccess, result.Error);

        return result.Data!;
    }

    [TestMethod]
    public async Task GetTodayAsync_GivesStaffTodaysPartiesAtTheirLocation()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        (_, Location other) = await SchedulingTestHelpers.SeedCompanyAsync(_options, "Elsewhere", "Leeds");
        PartyBooking today = await AddPartyAsync(location, Noon);
        await AddPartyAsync(location, Noon.AddDays(1));
        await AddPartyAsync(location, Noon, x => x.Status = PartyBookingStatus.Cancelled);
        await AddPartyAsync(other, Noon);

        PartyDayBoard board = Ok(await Service().GetTodayAsync(SchedulingTestHelpers.StaffScopeFor(location), location.Id));

        PartyDayParty party = board.Parties.Single();
        Assert.AreEqual(today.Id, party.Id);
        Assert.AreEqual("Ava, 7", party.ShortTitle);
        CollectionAssert.AreEqual(
            new[] { PartyDayStepKind.Arrival, PartyDayStepKind.Food, PartyDayStepKind.Finish, PartyDayStepKind.ClearRoom },
            party.Steps.Select(x => x.Kind).ToArray());
    }

    [TestMethod]
    public async Task EveryMethod_RefusesAnotherLocation()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        (_, Location other) = await SchedulingTestHelpers.SeedCompanyAsync(_options, "Elsewhere", "Leeds");
        PartyBooking party = await AddPartyAsync(location, Noon);
        PartyDayService service = Service();

        foreach (LocationScope scope in new[] { SchedulingTestHelpers.StaffScopeFor(other), SchedulingTestHelpers.ManagerScopeFor(other) })
        {
            Assert.IsFalse((await service.GetTodayAsync(scope, location.Id)).IsSuccess);
            Assert.IsFalse((await service.MarkAsync(scope, party.Id, PartyDayStepKind.Arrival, Host)).IsSuccess);
            Assert.IsFalse((await service.UndoAsync(scope, party.Id, PartyDayStepKind.Arrival, Host)).IsSuccess);
            Assert.IsFalse((await service.SetDelayAsync(scope, party.Id, 15, Host)).IsSuccess);
        }

        await using ApplicationDbContext ctx = new(_options);
        Assert.AreEqual(0, await ctx.PartyDaySteps.CountAsync());
    }

    [TestMethod]
    public async Task EveryMethod_RefusesWhenPartiesAreSwitchedOffThere()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        PartyBooking party = await AddPartyAsync(location, Noon);
        _switchedOn = false;

        Assert.IsFalse((await Service().GetTodayAsync(SchedulingTestHelpers.AdminScope, location.Id)).IsSuccess);
        Assert.IsFalse((await Service().MarkAsync(SchedulingTestHelpers.AdminScope, party.Id, PartyDayStepKind.Arrival, Host)).IsSuccess);
    }

    [TestMethod]
    public async Task MarkAsync_RecordsWhoAndWhen_AndTellsOpenPages()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        PartyBooking party = await AddPartyAsync(location, Noon);
        List<int> told = [];
        _events.OnChanged += told.Add;
        _clock.Advance(TimeSpan.FromMinutes(4));

        PartyDayParty after = Ok(await Service().MarkAsync(SchedulingTestHelpers.StaffScopeFor(location), party.Id, PartyDayStepKind.Arrival, Host));

        Assert.AreEqual(Noon.AddMinutes(4), after.Step(PartyDayStepKind.Arrival)!.DoneUtc);
        Assert.AreEqual(PartyDayStepKind.Food, after.Next!.Kind);
        CollectionAssert.AreEqual(new[] { location.Id }, told);

        await using ApplicationDbContext ctx = new(_options);
        Assert.AreEqual(Host, (await ctx.PartyDaySteps.SingleAsync()).DoneByUserId);
    }

    [TestMethod]
    public async Task MarkAsync_TwoPeoplePressingTheSameButton_LeavesOneMark()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        PartyBooking party = await AddPartyAsync(location, Noon);
        LocationScope staff = SchedulingTestHelpers.StaffScopeFor(location);

        Ok(await Service().MarkAsync(staff, party.Id, PartyDayStepKind.Arrival, Host));
        _clock.Advance(TimeSpan.FromMinutes(1));
        PartyDayParty after = Ok(await Service().MarkAsync(staff, party.Id, PartyDayStepKind.Arrival, "someone-else"));

        Assert.AreEqual(Noon, after.Step(PartyDayStepKind.Arrival)!.DoneUtc);
        await using ApplicationDbContext ctx = new(_options);
        Assert.AreEqual(1, await ctx.PartyDaySteps.CountAsync());
    }

    [TestMethod]
    public async Task MarkAsync_RefusesAStepThatIsntNext_AndPartiesOnOtherDays()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        PartyBooking party = await AddPartyAsync(location, Noon);
        PartyBooking tomorrow = await AddPartyAsync(location, Noon.AddDays(1));
        LocationScope staff = SchedulingTestHelpers.StaffScopeFor(location);

        Assert.IsFalse((await Service().MarkAsync(staff, party.Id, PartyDayStepKind.Finish, Host)).IsSuccess);
        Assert.IsFalse((await Service().MarkAsync(staff, party.Id, PartyDayStepKind.LaserTag, Host)).IsSuccess);
        Assert.IsFalse((await Service().MarkAsync(staff, tomorrow.Id, PartyDayStepKind.Arrival, Host)).IsSuccess);
    }

    [TestMethod]
    public async Task UndoAsync_TakesBackOnlyTheLastMark_WhichCanThenBeMadeAgain()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        PartyBooking party = await AddPartyAsync(location, Noon);
        LocationScope staff = SchedulingTestHelpers.StaffScopeFor(location);
        await Service().MarkAsync(staff, party.Id, PartyDayStepKind.Arrival, Host);
        await Service().MarkAsync(staff, party.Id, PartyDayStepKind.Food, Host);

        Assert.IsFalse((await Service().UndoAsync(staff, party.Id, PartyDayStepKind.Arrival, Host)).IsSuccess);
        Assert.AreEqual(PartyDayStepKind.Food, Ok(await Service().UndoAsync(staff, party.Id, PartyDayStepKind.Food, Host)).Next!.Kind);

        _clock.Advance(TimeSpan.FromMinutes(10));
        PartyDayParty again = Ok(await Service().MarkAsync(staff, party.Id, PartyDayStepKind.Food, Host));
        Assert.AreEqual(Noon.AddMinutes(10), again.Step(PartyDayStepKind.Food)!.DoneUtc);
    }

    [TestMethod]
    public async Task SetDelayAsync_MovesWhatIsStillToCome_AndLeavesTheBookingAlone()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        PartyBooking party = await AddPartyAsync(location, Noon);
        LocationScope staff = SchedulingTestHelpers.StaffScopeFor(location);

        PartyDayParty after = Ok(await Service().SetDelayAsync(staff, party.Id, 15, Host));

        Assert.AreEqual(Noon.AddMinutes(90), after.Step(PartyDayStepKind.Food)!.DueUtc);
        Assert.AreEqual(Noon.AddMinutes(75), after.Step(PartyDayStepKind.Food)!.PlannedUtc);
        Assert.IsFalse((await Service().SetDelayAsync(staff, party.Id, -5, Host)).IsSuccess);
        Assert.IsFalse((await Service().SetDelayAsync(staff, party.Id, PartyDayRules.MaxDelayMinutes + 1, Host)).IsSuccess);

        await using ApplicationDbContext ctx = new(_options);
        Assert.AreEqual(party.EndUtc, (await ctx.PartyBookings.SingleAsync()).EndUtc);
    }

    [TestMethod]
    public async Task APartyMovedToAnotherDay_StartsAgain()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        PartyBooking party = await AddPartyAsync(location, Noon);
        LocationScope staff = SchedulingTestHelpers.StaffScopeFor(location);
        await Service().MarkAsync(staff, party.Id, PartyDayStepKind.Arrival, Host);
        await Service().SetDelayAsync(staff, party.Id, 30, Host);

        await using (ApplicationDbContext ctx = new(_options))
        {
            PartyBooking moved = await ctx.PartyBookings.SingleAsync();
            (moved.StartUtc, moved.EndUtc, moved.EatTimeUtc) = (Noon.AddDays(7), Noon.AddDays(7).AddHours(2), null);
            await ctx.SaveChangesAsync();
        }

        _clock.Advance(TimeSpan.FromDays(7));
        PartyDayParty after = Ok(await Service().GetTodayAsync(staff, location.Id)).Parties.Single();

        Assert.AreEqual(PartyDayStepKind.Arrival, after.Next!.Kind);
        Assert.AreEqual(0, after.DelayMinutes);
    }

    [TestMethod]
    public async Task Phone_IsOnlyGivenWhileThePartyIsLateToArrive()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        PartyBooking party = await AddPartyAsync(location, Noon);
        LocationScope staff = SchedulingTestHelpers.StaffScopeFor(location);

        _clock.Advance(TimeSpan.FromMinutes(4));
        Assert.IsNull(Ok(await Service().GetTodayAsync(staff, location.Id)).Parties.Single().Phone);

        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual("07700 900123", Ok(await Service().GetTodayAsync(staff, location.Id)).Parties.Single().Phone);

        Assert.IsNull(Ok(await Service().MarkAsync(staff, party.Id, PartyDayStepKind.Arrival, Host)).Phone);
    }

    [TestMethod]
    public async Task AnImportedPartyWithNoFoodTime_UsesTheLocationsUsualOne()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        await AddPartyAsync(location, Noon, x => x.EatTimeUtc = null);
        LocationScope staff = SchedulingTestHelpers.StaffScopeFor(location);
        Assert.IsNull(Ok(await Service().GetTodayAsync(staff, location.Id)).Parties.Single().Step(PartyDayStepKind.Food));

        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.PartyLocationSettings.Add(new PartyLocationSettings { Id = Guid.NewGuid(), LocationId = location.Id, EatTimeOffsetMinutes = 60 });
            await ctx.SaveChangesAsync();
        }

        Assert.AreEqual(Noon.AddHours(1), Ok(await Service().GetTodayAsync(staff, location.Id)).Parties.Single().Step(PartyDayStepKind.Food)!.DueUtc);
    }

    [TestMethod]
    public async Task AForgottenParty_LeavesTheListAnHourAfterItWasToBeCleared()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        await AddPartyAsync(location, Noon);
        PartyDayParty party = Ok(await Service().GetTodayAsync(SchedulingTestHelpers.StaffScopeFor(location), location.Id)).Parties.Single();

        Assert.IsTrue(PartyDayRules.IsOnList(party, Noon.AddMinutes(189)));
        Assert.IsFalse(PartyDayRules.IsOnList(party, Noon.AddMinutes(190)));
    }

    [TestMethod]
    public async Task ADayWithoutParties_SaysWhenTheNextOneIs()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        await AddPartyAsync(location, Noon.AddDays(9));
        await AddPartyAsync(location, Noon.AddDays(4));

        PartyDayBoard board = Ok(await Service().GetTodayAsync(SchedulingTestHelpers.StaffScopeFor(location), location.Id));

        Assert.AreEqual(0, board.Parties.Count);
        Assert.AreEqual(Noon.AddDays(4), board.NextPartyUtc);
    }

    [TestMethod]
    public async Task Rooms_SayWhoIsInEachAndWarnWhenTheNextPartyIsClose()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        LocationScope staff = SchedulingTestHelpers.StaffScopeFor(location);
        PartyBooking first = await AddPartyAsync(location, Noon, x => x.Room = "Room 1");
        PartyBooking second = await AddPartyAsync(location, Noon.AddMinutes(130), x => (x.Room, x.ChildName) = ("room 1", "Ben"));
        await AddPartyAsync(location, Noon.AddMinutes(180), x => x.Room = "Room 2");
        await Service().MarkAsync(staff, first.Id, PartyDayStepKind.Arrival, Host);

        List<PartyDayRoom> rooms = PartyDayRules.Rooms(Ok(await Service().GetTodayAsync(staff, location.Id)), Noon);

        Assert.AreEqual(2, rooms.Count);
        Assert.AreEqual(first.Id, rooms[0].Current!.Id);
        Assert.AreEqual(second.Id, rooms[0].Next!.Id);
        Assert.IsTrue(rooms[0].IsTight);
        Assert.IsNull(rooms[1].Current);
        Assert.IsFalse(rooms[1].IsTight);
    }

    [TestMethod]
    public async Task RoomClash_WarnsOnlyWhenTheDelayRunsIntoTheNextParty()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        LocationScope staff = SchedulingTestHelpers.StaffScopeFor(location);
        PartyBooking first = await AddPartyAsync(location, Noon, x => x.Room = "Room 1");
        PartyBooking second = await AddPartyAsync(location, Noon.AddMinutes(130), x => x.Room = "Room 1");
        PartyDayBoard board = Ok(await Service().GetTodayAsync(staff, location.Id));
        PartyDayParty party = board.Parties.Single(x => x.Id == first.Id);

        Assert.IsNull(PartyDayRules.RoomClash(board, party, 10, Noon));
        Assert.AreEqual(second.Id, PartyDayRules.RoomClash(board, party, 15, Noon)!.Id);
        Assert.IsNull(PartyDayRules.RoomClash(board, board.Parties.Single(x => x.Id == second.Id), 60, Noon));
    }

    // Laser parties need Room 1 from 25 minutes after they arrive.
    private async Task SetRoomRuleAsync(Location location, bool on = true)
    {
        await using ApplicationDbContext ctx = new(_options);
        PartyRoom room = new() { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Room 1" };
        ctx.PartyRooms.Add(room);
        ctx.PartyLocationSettings.Add(new PartyLocationSettings { Id = Guid.NewGuid(), LocationId = location.Id, AutoRoomEnabled = on });
        ctx.PartyRoomRules.AddRange(
            new PartyRoomRule { CompanyId = location.CompanyId, LocationId = location.Id, Words = "laser", RoomIds = [room.Id], FromMinutes = 25 },
            new PartyRoomRule { CompanyId = location.CompanyId, LocationId = location.Id, SortOrder = 1, AllOthers = true, RoomIds = [room.Id] });
        await ctx.SaveChangesAsync();
    }

    [TestMethod]
    [DataRow(true, 130, false, 34, 36)]
    [DataRow(true, 110, true, 14, 16)]
    [DataRow(false, 130, true, 9, 11)]
    public async Task RoomWarnings_CountFromWhenThePartyNeedsItsRoom(bool rulesOn, int arrivesAfter, bool isTight, int fits, int clashes)
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        await SetRoomRuleAsync(location, rulesOn);
        LocationScope staff = SchedulingTestHelpers.StaffScopeFor(location);
        PartyBooking first = await AddPartyAsync(location, Noon, x => x.Room = "Room 1");
        PartyBooking laser = await AddPartyAsync(location, Noon.AddMinutes(arrivesAfter), x => (x.Room, x.PartyType) = ("Room 1", "Laser"));
        await Service().MarkAsync(staff, first.Id, PartyDayStepKind.Arrival, Host);

        PartyDayBoard board = Ok(await Service().GetTodayAsync(staff, location.Id));
        PartyDayRoom room = PartyDayRules.Rooms(board, Noon).Single();
        PartyDayParty there = board.Parties.Single(x => x.Id == first.Id);

        Assert.AreEqual(laser.Id, room.Next!.Id);
        Assert.AreEqual(isTight, room.IsTight);
        Assert.IsNull(PartyDayRules.RoomClash(board, there, fits, Noon));
        Assert.AreEqual(laser.Id, PartyDayRules.RoomClash(board, there, clashes, Noon)?.Id);
    }

    [TestMethod]
    public async Task RoomWarnings_StillCountAPartyThatHasArrivedButIsNotInItsRoomYet()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        await SetRoomRuleAsync(location);
        LocationScope staff = SchedulingTestHelpers.StaffScopeFor(location);
        PartyBooking first = await AddPartyAsync(location, Noon, x => x.Room = "Room 1");
        PartyBooking laser = await AddPartyAsync(location, Noon.AddMinutes(110), x => (x.Room, x.PartyType) = ("Room 1", "Laser"));
        await Service().MarkAsync(staff, first.Id, PartyDayStepKind.Arrival, Host);
        await Service().MarkAsync(staff, laser.Id, PartyDayStepKind.Arrival, Host);

        PartyDayBoard board = Ok(await Service().GetTodayAsync(staff, location.Id));
        PartyDayParty there = board.Parties.Single(x => x.Id == first.Id);
        PartyDayRoom room = PartyDayRules.Rooms(board, Noon.AddMinutes(112)).Single();

        Assert.AreEqual(first.Id, room.Current!.Id);
        Assert.AreEqual(laser.Id, room.Next!.Id);
        Assert.IsTrue(room.IsTight);
        Assert.AreEqual(laser.Id, PartyDayRules.RoomClash(board, there, 20, Noon.AddMinutes(112))?.Id);
        Assert.IsNull(PartyDayRules.RoomClash(board, there, 20, Noon.AddMinutes(136)), "it's in the room by now");
    }

    [TestMethod]
    public async Task Rooms_FollowTheRoomTimes_WhenPartiesOnlyHaveTheRoomForPartOfTheirTime()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        await SetRoomRuleAsync(location);

        await using (ApplicationDbContext ctx = new(_options))
        {
            // Laser parties have it from 75 minutes in, and the others for their first 45.
            (await ctx.PartyRoomRules.SingleAsync(x => !x.AllOthers)).FromMinutes = 75;
            (await ctx.PartyRoomRules.SingleAsync(x => x.AllOthers)).ForMinutes = 45;
            await ctx.SaveChangesAsync();
        }

        LocationScope staff = SchedulingTestHelpers.StaffScopeFor(location);
        PartyBooking laser = await AddPartyAsync(location, Noon, x => (x.Room, x.PartyType) = ("Room 1", "Laser"));
        PartyBooking first = await AddPartyAsync(location, Noon.AddMinutes(15), x => x.Room = "Room 1");
        await Service().MarkAsync(staff, laser.Id, PartyDayStepKind.Arrival, Host);
        await Service().MarkAsync(staff, first.Id, PartyDayStepKind.Arrival, Host);
        PartyDayBoard board = Ok(await Service().GetTodayAsync(staff, location.Id));
        PartyDayParty there = board.Parties.Single(x => x.Id == first.Id);

        (Guid?, Guid?) At(int minutes) => PartyDayRules.Rooms(board, Noon.AddMinutes(minutes)).Single() is PartyDayRoom room ? (room.Current?.Id, room.Next?.Id) : default;

        Assert.AreEqual((first.Id, laser.Id), At(20), "the one that arrived first has the room second");
        Assert.AreEqual((null, laser.Id), At(65), "the room is free once the first is done with it");
        Assert.AreEqual((laser.Id, null), At(80));
        Assert.IsNull(PartyDayRules.RoomClash(board, there, 14, Noon.AddMinutes(20)));
        Assert.AreEqual(laser.Id, PartyDayRules.RoomClash(board, there, 30, Noon.AddMinutes(20))?.Id);
    }

    [TestMethod]
    public async Task RoomWarnings_LeaveOutAPartyThatIsOutBeforeThisOneGoesIn_OrHasLeft()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        await SetRoomRuleAsync(location);

        await using (ApplicationDbContext ctx = new(_options))
        {
            (await ctx.PartyRoomRules.SingleAsync(x => !x.AllOthers)).FromMinutes = 75;
            (await ctx.PartyRoomRules.SingleAsync(x => x.AllOthers)).ForMinutes = 45;
            await ctx.SaveChangesAsync();
        }

        LocationScope staff = SchedulingTestHelpers.StaffScopeFor(location);
        PartyBooking laser = await AddPartyAsync(location, Noon, x => (x.Room, x.PartyType, x.EatTimeUtc) = ("Room 1", "Laser", null));
        await AddPartyAsync(location, Noon.AddMinutes(15), x => x.Room = "Room 1");
        PartyDayBoard board = Ok(await Service().GetTodayAsync(staff, location.Id));

        Assert.IsNull(PartyDayRules.RoomClash(board, board.Parties.Single(x => x.Id == laser.Id), 0, Noon), "the other has the room first");

        await Service().MarkAsync(staff, laser.Id, PartyDayStepKind.Arrival, Host);
        await Service().MarkAsync(staff, laser.Id, PartyDayStepKind.Finish, Host);
        PartyDayParty left = Ok(await Service().GetTodayAsync(staff, location.Id)).Parties.Single(x => x.Id == laser.Id);

        Assert.IsFalse(left.IsWaitingForRoom(Noon.AddMinutes(20)));
    }

    [TestMethod]
    public async Task AWholeVenueParty_IsInEveryRoom()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        LocationScope staff = SchedulingTestHelpers.StaffScopeFor(location);
        PartyBooking first = await AddPartyAsync(location, Noon, x => x.Room = "Room 1");
        PartyBooking whole = await AddPartyAsync(location, Noon.AddMinutes(130), x => x.RoomSource = PartyRoomSource.WholeVenue);
        await Service().MarkAsync(staff, first.Id, PartyDayStepKind.Arrival, Host);
        PartyDayBoard board = Ok(await Service().GetTodayAsync(staff, location.Id));

        Assert.AreEqual("Whole venue", board.Parties.Single(x => x.Id == whole.Id).Place);
        Assert.AreEqual(whole.Id, PartyDayRules.Rooms(board, Noon).Single(x => x.Name == "Room 1").Next!.Id);
        Assert.AreEqual(whole.Id, PartyDayRules.RoomClash(board, board.Parties.Single(x => x.Id == first.Id), 15, Noon)!.Id);
    }

    [TestMethod]
    public async Task ADelay_IsDroppedWhenThePartyIsBookedForALaterTimeTheSameDay()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        LocationScope staff = SchedulingTestHelpers.StaffScopeFor(location);
        PartyBooking party = await AddPartyAsync(location, Noon);
        await Service().SetDelayAsync(staff, party.Id, 30, Host);

        await using (ApplicationDbContext ctx = new(_options))
        {
            (await ctx.PartyBookings.SingleAsync()).StartUtc = Noon.AddMinutes(30);
            await ctx.SaveChangesAsync();
        }

        PartyDayParty after = Ok(await Service().GetTodayAsync(staff, location.Id)).Parties.Single();
        Assert.AreEqual(0, after.DelayMinutes);
        Assert.AreEqual(Noon.AddMinutes(30), after.Steps[0].DueUtc);
    }

    [TestMethod]
    public async Task Phone_GoesOnceAPartyNobodyMarkedWouldBeOver()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        await AddPartyAsync(location, Noon);
        _clock.Advance(TimeSpan.FromHours(2));

        Assert.IsNull(Ok(await Service().GetTodayAsync(SchedulingTestHelpers.StaffScopeFor(location), location.Id)).Parties.Single().Phone);
    }

    [TestMethod]
    public async Task APartyStillGoingAfterMidnight_CanBeFinished()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        LocationScope staff = SchedulingTestHelpers.StaffScopeFor(location);
        await AddPartyAsync(location, Noon);
        PartyBooking late = await AddPartyAsync(location, Noon.AddHours(8), x => (x.EndUtc, x.EatTimeUtc) = (Noon.AddHours(12.5), null));
        _clock.Advance(TimeSpan.FromHours(8));
        Ok(await Service().MarkAsync(staff, late.Id, PartyDayStepKind.Arrival, Host));
        _clock.Advance(TimeSpan.FromMinutes(275));

        PartyDayParty party = Ok(await Service().GetTodayAsync(staff, location.Id)).Parties.Single();
        Assert.AreEqual(late.Id, party.Id);
        Assert.IsTrue(party.HasArrived);
        Assert.IsTrue(Ok(await Service().MarkAsync(staff, late.Id, PartyDayStepKind.Finish, Host)).HasLeft);

        _clock.Advance(TimeSpan.FromHours(2));
        Assert.IsFalse((await Service().MarkAsync(staff, late.Id, PartyDayStepKind.ClearRoom, Host)).IsSuccess);
    }

    [TestMethod]
    public async Task Rooms_ShowThePartyThatIsIn_NotOneThatLeftOrNeverCame()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        LocationScope staff = SchedulingTestHelpers.StaffScopeFor(location);
        await AddPartyAsync(location, Noon, x => x.Room = "Room 1");
        PartyBooking left = await AddPartyAsync(location, Noon.AddMinutes(5), x => (x.Room, x.EatTimeUtc) = ("Room 1", null));
        PartyBooking inside = await AddPartyAsync(location, Noon.AddMinutes(130), x => x.Room = "Room 1");
        await Service().MarkAsync(staff, left.Id, PartyDayStepKind.Arrival, Host);
        await Service().MarkAsync(staff, left.Id, PartyDayStepKind.Finish, Host);
        await Service().MarkAsync(staff, inside.Id, PartyDayStepKind.Arrival, Host);

        PartyDayRoom room = PartyDayRules.Rooms(Ok(await Service().GetTodayAsync(staff, location.Id)), Noon.AddMinutes(130)).Single();

        Assert.AreEqual(inside.Id, room.Current!.Id);
        Assert.IsNull(room.Next);
        Assert.IsFalse(room.IsTight);
    }

    private async Task ShowNamesAsync(int companyId, bool show)
    {
        await using ApplicationDbContext ctx = new(_options);
        (await ctx.Companies.SingleAsync(x => x.Id == companyId)).ShowPartyNamesOnScreens = show;
        await ctx.SaveChangesAsync();
    }

    [TestMethod]
    [DataRow(false, "Party", "Party")]
    [DataRow(true, "Ava, turning 7", "Ava, 7")]
    public async Task GetScreenAsync_ShowsNamesAndAgesOnlyWhenTheScreenAsks_WhateverTheCompanySetting(bool asked, string title, string shortTitle)
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        await AddPartyAsync(location, Noon, x => x.ChildName = "Ava Sample");
        await ShowNamesAsync(location.CompanyId, !asked);

        PartyDayParty party = Ok(await Service().GetScreenAsync(SchedulingTestHelpers.AdminScope with { CompanyId = location.CompanyId }, null, location.CompanyId, location.Id, showNames: asked, showAllergies: false)).Board.Parties.Single();

        Assert.AreEqual(asked ? "Ava" : null, party.ChildName);
        Assert.AreEqual(asked ? 7 : null, party.ChildAge);
        Assert.AreEqual(title, party.Title);
        Assert.AreEqual(shortTitle, party.ShortTitle);
    }

    [TestMethod]
    public async Task GetScreenAsync_NeverSendsWhatAnybodyWalkingPastShouldntRead()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        await AddPartyAsync(location, Noon.AddHours(-1), x =>
        {
            x.AllergyNotes = "Nuts";
            x.Notes = "Parents are separated";
        });
        await AddPartyAsync(location, Noon, x =>
        {
            x.HireKind = PrivateHireKind.PlayOnly;
            x.ContactName = "Northgate Scouts";
            x.AllergyNotes = "Sesame";
        });
        PartyDayService service = Service();
        IReadOnlyList<PartyDayParty> staff = Ok(await service.GetTodayAsync(SchedulingTestHelpers.AdminScope, location.Id)).Parties;
        Assert.IsNotNull(staff[0].Phone);
        Assert.AreEqual("Sesame", staff[1].AllergyNotes, "Staff see a hire's allergies like a party's.");

        IReadOnlyList<PartyDayParty> parties = Ok(await service.GetScreenAsync(SchedulingTestHelpers.AdminScope with { CompanyId = location.CompanyId }, null, location.CompanyId, location.Id, showNames: true, showAllergies: false)).Board.Parties;

        Assert.AreEqual(2, parties.Count);
        Assert.IsTrue(parties.All(x => x.Phone is null && x.Notes is null && x.AllergyNotes is null && !x.HasAllergies && x.HostUserId is null));
        Assert.AreEqual("Private hire", parties[1].Title);
        Assert.AreEqual("Private hire", parties[1].ShortTitle);
    }

    [TestMethod]
    public async Task GetScreenAsync_RefusesAnotherCompanysLocation()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        (_, Location other) = await SchedulingTestHelpers.SeedCompanyAsync(_options, "Elsewhere", "Leeds");
        await AddPartyAsync(other, Noon);

        Assert.IsFalse((await Service().GetScreenAsync(null, null, location.CompanyId, other.Id, showNames: false, showAllergies: false)).IsSuccess);
    }

    [TestMethod]
    public async Task GetScreenAsync_WithNoLocationChosen_UsesTheCompanysOnlyOne()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        await AddPartyAsync(location, Noon);

        Assert.AreEqual(location.Id, Ok(await Service().GetScreenAsync(null, null, location.CompanyId, null, showNames: false, showAllergies: false)).Board.LocationId);

        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.Locations.Add(new Location { Name = "Second", CompanyId = location.CompanyId, IsActive = true });
            await ctx.SaveChangesAsync();
        }

        Assert.IsFalse((await Service().GetScreenAsync(null, null, location.CompanyId, null, showNames: false, showAllergies: false)).IsSuccess);
    }

    [TestMethod]
    public async Task GetScreenAsync_RefusesWhenPartiesAreSwitchedOffThere()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        _switchedOn = false;

        Assert.IsFalse((await Service().GetScreenAsync(null, null, location.CompanyId, location.Id, showNames: false, showAllergies: false)).IsSuccess);
    }

    [TestMethod]
    public async Task GetScreenAsync_SaysOnlyThatThereAreAllergies_WhenTheScreenAsks()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        await AddPartyAsync(location, Noon.AddHours(-1), x =>
        {
            x.AllergyNotes = "Nuts";
            x.Notes = "Parents are separated";
        });

        PartyDayParty party = Ok(await Service().GetScreenAsync(SchedulingTestHelpers.AdminScope with { CompanyId = location.CompanyId }, null, location.CompanyId, location.Id, showNames: false, showAllergies: true)).Board.Parties.Single();

        Assert.IsTrue(party.HasAllergies);
        Assert.IsNull(party.AllergyNotes, "A screen says there are allergies, never what they are.");
        Assert.IsNull(party.Notes);
        Assert.IsNull(party.Phone);
        Assert.AreEqual("Party", party.Title);
    }

    [TestMethod]
    [DataRow(false, true, true)]
    [DataRow(false, false, false)]
    [DataRow(true, false, true)]
    public async Task GetScreenAsync_NamesNobody_ToSomebodySignedInAtAnotherLocation(bool isAdmin, bool atThisLocation, bool named)
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        await AddPartyAsync(location, Noon, x => x.AllergyNotes = "Nuts");
        LocationScope viewer = new(isAdmin, atThisLocation ? location.Id : location.Id + 1000, location.CompanyId, null);

        PartyDayParty party = Ok(await Service().GetScreenAsync(viewer, null, location.CompanyId, location.Id, showNames: true, showAllergies: true)).Board.Parties.Single();

        Assert.AreEqual(named, party.ChildName is not null);
        Assert.AreEqual(named, party.HasAllergies);
    }

    [TestMethod]
    public async Task GetScreenAsync_WithNoLocationChosen_UsesTheViewers()
    {
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);

        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.Locations.Add(new Location { Name = "Second", CompanyId = location.CompanyId, IsActive = true });
            await ctx.SaveChangesAsync();
        }

        LocationScope viewer = new(false, location.Id, location.CompanyId, null);

        Assert.AreEqual(location.Id, Ok(await Service().GetScreenAsync(viewer, null, location.CompanyId, null, showNames: false, showAllergies: false)).Board.LocationId);
    }

    // A kiosk that may show both, unless the test changes something about it. The company has two
    // locations, so none can be assumed.
    private async Task<PartyDayParty> LoadForKioskAsync(Action<PartyDayWidget, Dashboard, Client, Location>? change = null, string? token = "good", bool oneLocation = false, bool staffMaySee = true)
    {
        _options = SchedulingTestHelpers.GetInMemoryOptions();
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        await AddPartyAsync(location, Noon, x => x.AllergyNotes = "Nuts");
        Location second = new() { CompanyId = location.CompanyId, Name = "Second", IsActive = !oneLocation };
        Dashboard dashboard = new() { Id = Guid.NewGuid(), Name = "Laser PC", IsActive = true, CompanyId = location.CompanyId };
        PartyDayWidget widget = new() { DashboardId = dashboard.Id, LocationId = location.Id, ShowNames = true, ShowAllergies = true };
        Client kiosk = new() { Id = Guid.NewGuid(), Name = "Laser PC", CompanyId = location.CompanyId, LocationId = location.Id };

        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.Locations.Add(second);
            await ctx.SaveChangesAsync();
            change?.Invoke(widget, dashboard, kiosk, second);
            ctx.AddRange(dashboard, widget, kiosk);
            await ctx.SaveChangesAsync();
        }

        PartyDayParty party = Ok(await Service().GetScreenAsync(null, new PartyDayKiosk(widget.Id, kiosk.Id, token, staffMaySee), location.CompanyId, location.Id, showNames: true, showAllergies: true)).Board.Parties.Single();
        Assert.IsNull(party.AllergyNotes);

        return party;
    }

    [TestMethod]
    public async Task GetScreenAsync_ShowsNamesAndAllergies_OnAKioskSetToTheSameLocation()
    {
        PartyDayParty party = await LoadForKioskAsync();

        Assert.IsNotNull(party.ChildName);
        Assert.IsTrue(party.HasAllergies);

        party = await LoadForKioskAsync((widget, _, kiosk, _) => (widget.LocationId, kiosk.LocationId) = (null, null), oneLocation: true);

        Assert.IsNotNull(party.ChildName, "With one location, none needs choosing.");
        Assert.IsTrue(party.HasAllergies);
    }

    [TestMethod]
    public async Task GetScreenAsync_TakesEachSwitchFromTheSavedWidget()
    {
        PartyDayParty noNames = await LoadForKioskAsync((widget, _, _, _) => widget.ShowNames = false);
        PartyDayParty noAllergies = await LoadForKioskAsync((widget, _, _, _) => widget.ShowAllergies = false);

        Assert.IsNull(noNames.ChildName);
        Assert.IsTrue(noNames.HasAllergies);
        Assert.IsNotNull(noAllergies.ChildName);
        Assert.IsFalse(noAllergies.HasAllergies);
    }

    [TestMethod]
    public async Task GetScreenAsync_ShowsAKioskNeither_OtherwiseOrWhenInDoubt()
    {
        (string Why, Action<PartyDayWidget, Dashboard, Client, Location> Change)[] cases =
        [
            ("the kiosk has no location", (_, _, kiosk, _) => kiosk.LocationId = null),
            ("the kiosk is at another location", (_, _, kiosk, second) => kiosk.LocationId = second.Id),
            ("the kiosk is another company's", (_, _, kiosk, _) => kiosk.CompanyId += 100),
            ("the widget has no location", (widget, _, _, _) => widget.LocationId = null),
            ("the widget is for another location", (widget, _, _, second) => widget.LocationId = second.Id),
            ("the widget was removed", (widget, _, _, _) => widget.IsActive = false),
            ("the dashboard was deleted", (_, dashboard, _, _) => dashboard.IsActive = false),
            ("the dashboard is another company's", (_, dashboard, _, _) => dashboard.CompanyId += 100)
        ];

        foreach ((string why, Action<PartyDayWidget, Dashboard, Client, Location> change) in cases)
        {
            AssertNeither(await LoadForKioskAsync(change), why);
        }

        AssertNeither(await LoadForKioskAsync(token: null), "the screen has no kiosk token");
        AssertNeither(await LoadForKioskAsync(token: "guess"), "the kiosk token is wrong");
        AssertNeither(await LoadForKioskAsync(staffMaySee: false), "nobody has signed in");
    }

    private static void AssertNeither(PartyDayParty party, string why)
    {
        Assert.IsNull(party.ChildName, $"Named a child although {why}.");
        Assert.IsNull(party.ChildAge, $"Gave a child's age although {why}.");
        Assert.IsFalse(party.HasAllergies, $"Said there were allergies although {why}.");
    }
}
