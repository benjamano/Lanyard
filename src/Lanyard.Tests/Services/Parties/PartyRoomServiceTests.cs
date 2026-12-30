using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Parties;

[TestClass]
public class PartyRoomServiceTests
{
    private const string ActingUser = "acting-user";

    private static PartyRoomService GetService(DbContextOptions<ApplicationDbContext> options, IPartyScheduleProvider? schedule = null) =>
        new(SchedulingTestHelpers.GetFactory(options), schedule);

    private static async Task<PartyRoom> AddAsync(DbContextOptions<ApplicationDbContext> options, Location location, string name)
    {
        Result<PartyRoom> result = await GetService(options).AddRoomAsync(SchedulingTestHelpers.ManagerScopeFor(location), location.Id, name, ActingUser);

        Assert.IsTrue(result.IsSuccess, result.Error);

        return result.Data!;
    }

    private static async Task<List<string>> NamesAsync(DbContextOptions<ApplicationDbContext> options, Location location) =>
        [.. (await GetService(options).GetRoomsAsync(SchedulingTestHelpers.ManagerScopeFor(location), location.Id)).Data!.Select(x => x.Name)];

    private static PartyBooking Booking(Location location, string? room, PartyBookingStatus status = PartyBookingStatus.Booked) => new()
    {
        Id = Guid.NewGuid(),
        CompanyId = location.CompanyId,
        LocationId = location.Id,
        StartUtc = new DateTime(2026, 3, 14, 10, 0, 0, DateTimeKind.Utc),
        EndUtc = new DateTime(2026, 3, 14, 12, 0, 0, DateTimeKind.Utc),
        ChildName = "Lily",
        ContactName = "Sam Parent",
        ContactPhone = "07700 900123",
        ExpectedChildren = 10,
        Room = room,
        Status = status,
        CreateDate = DateTime.UtcNow,
        CreateByUserId = ActingUser
    };

    private static string InRoom(int locationId, string room) =>
        AutomationConditionParameters.Serialize(new PartyInProgressConditionParameters(locationId, room, true));

    private static string ShowOnly(int locationId, string room) => WidgetShowConditions.Serialize(
        [new AutomationRuleCondition { ConditionType = AutomationConditionType.PartyInProgress, ParametersJson = InRoom(locationId, room), IsActive = true }])!;

    [TestMethod]
    public async Task AddRoomAsync_TidiesTheNameAndPutsItLast()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);

        await AddAsync(options, location, "Room 2");
        await AddAsync(options, location, "  Café   tables ");

        CollectionAssert.AreEqual(new[] { "Room 2", "Café tables" }, await NamesAsync(options, location));
    }

    [TestMethod]
    public async Task AddRoomAsync_RejectsBlankAndRepeatedNames()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);
        await AddAsync(options, location, "Room 2");

        foreach (string name in new[] { " ", "room  2", new string('a', PartyRooms.MaxLength + 1) })
        {
            Result<PartyRoom> result = await GetService(options).AddRoomAsync(SchedulingTestHelpers.AdminScope, location.Id, name, ActingUser);

            Assert.IsFalse(result.IsSuccess, $"'{name}' shouldn't be allowed.");
        }
    }

    [TestMethod]
    public async Task UpdateRoomAsync_ChangesOnlyTheSize_AndRefusesOneThatMakesNoSense()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);
        PartyRoom room = await AddAsync(options, location, "Room 2");
        Assert.IsNull(room.MaxChildren);

        foreach (int? size in new int?[] { 20, 1, PartyRoom.MaxChildrenLimit, null })
        {
            Result<PartyRoom> saved = await GetService(options).UpdateRoomAsync(SchedulingTestHelpers.AdminScope, room.Id, "Room 2", size, ActingUser);
            Assert.IsTrue(saved.IsSuccess, saved.Error);
            PartyRoom stored = (await GetService(options).GetRoomsAsync(SchedulingTestHelpers.AdminScope, location.Id)).Data!.Single();
            Assert.AreEqual(size, stored.MaxChildren);
            Assert.AreEqual("Room 2", stored.Name);
        }

        foreach (int size in new[] { 0, -1, PartyRoom.MaxChildrenLimit + 1 })
        {
            Assert.IsFalse((await GetService(options).UpdateRoomAsync(SchedulingTestHelpers.AdminScope, room.Id, "Room 2", size, ActingUser)).IsSuccess);
            Assert.IsFalse((await GetService(options).AddRoomAsync(SchedulingTestHelpers.AdminScope, location.Id, "Room 3", ActingUser, size)).IsSuccess);
        }
    }

    [TestMethod]
    public async Task EveryChange_IsRefusedToAManagerElsewhere()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);
        (_, Location other) = await SchedulingTestHelpers.SeedCompanyAsync(options, "Other Co", "Elsewhere");
        PartyRoom room = await AddAsync(options, location, "Room 1");
        await AddAsync(options, location, "Room 2");
        PartyRoomService service = GetService(options);
        Lanyard.Application.Services.Locations.LocationScope elsewhere = SchedulingTestHelpers.ManagerScopeFor(other);

        Assert.IsFalse((await service.GetRoomsAsync(elsewhere, location.Id)).IsSuccess);
        Assert.IsFalse((await service.GetUnlistedRoomsAsync(elsewhere, location.Id)).IsSuccess);
        Assert.IsFalse((await service.AddRoomAsync(elsewhere, location.Id, "Room 3", ActingUser)).IsSuccess);
        Assert.IsFalse((await service.UpdateRoomAsync(elsewhere, room.Id, "Mine", 5, ActingUser)).IsSuccess);
        Assert.IsFalse((await service.MoveRoomAsync(elsewhere, room.Id, 1, ActingUser)).IsSuccess);
        Assert.IsFalse((await service.RemoveRoomAsync(elsewhere, room.Id, ActingUser)).IsSuccess);

        CollectionAssert.AreEqual(new[] { "Room 1", "Room 2" }, await NamesAsync(options, location));
    }

    [TestMethod]
    public async Task MoveRoomAsync_WorksAcrossTheGapARemovedRoomLeaves()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);
        await AddAsync(options, location, "A");
        PartyRoom b = await AddAsync(options, location, "B");
        PartyRoom c = await AddAsync(options, location, "C");
        PartyRoomService service = GetService(options);

        await service.RemoveRoomAsync(SchedulingTestHelpers.AdminScope, b.Id, ActingUser);
        await service.MoveRoomAsync(SchedulingTestHelpers.AdminScope, c.Id, -1, ActingUser);

        CollectionAssert.AreEqual(new[] { "C", "A" }, await NamesAsync(options, location));

        // Already first: nothing to do, and nothing breaks.
        Assert.IsTrue((await service.MoveRoomAsync(SchedulingTestHelpers.AdminScope, c.Id, -1, ActingUser)).IsSuccess);
        CollectionAssert.AreEqual(new[] { "C", "A" }, await NamesAsync(options, location));

        await using ApplicationDbContext ctx = new(options);
        Assert.AreEqual(3, await ctx.PartyRooms.CountAsync(), "A removed room is kept, not deleted.");
    }

    [TestMethod]
    public async Task GetUnlistedRoomsAsync_CountsSpellingsTogetherAndLeavesOutListedRooms()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);
        await AddAsync(options, location, "Room 1");

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.PartyBookings.AddRange(
                Booking(location, "room 1"), Booking(location, "Table 4"), Booking(location, "Table 4"), Booking(location, "table  4 "),
                Booking(location, null), Booking(location, "Old room", PartyBookingStatus.Cancelled));
            await ctx.SaveChangesAsync();
        }

        Result<List<UnlistedPartyRoom>> result = await GetService(options).GetUnlistedRoomsAsync(SchedulingTestHelpers.AdminScope, location.Id);

        CollectionAssert.AreEqual(new[] { new UnlistedPartyRoom("Table 4", 3) }, result.Data);
    }

    [TestMethod]
    public async Task UpdateRoomAsync_ANewNameChangesItEverywhereTheRoomIsNamed()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);
        (_, Location other) = await SchedulingTestHelpers.SeedCompanyAsync(options, "Other Co", "Elsewhere");
        PartyRoom room = await AddAsync(options, location, "Room 2");

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.PartyBookings.AddRange(Booking(location, "room 2 "), Booking(location, "Room 20"), Booking(location, null), Booking(other, "Room 2"));
            ctx.Clients.AddRange(
                new Client { Id = Guid.NewGuid(), Name = "Here", CompanyId = location.CompanyId, LocationId = location.Id, PartyRoom = "Room 2" },
                new Client { Id = Guid.NewGuid(), Name = "There", CompanyId = other.CompanyId, LocationId = other.Id, PartyRoom = "Room 2" });
            ctx.AutomationRules.Add(new AutomationRule
            {
                Id = Guid.NewGuid(), Name = "Lights", CompanyId = location.CompanyId, IsActive = true, PartyLocationId = location.Id, PartyRoom = "Room 2",
                Conditions =
                [
                    new AutomationRuleCondition { Id = Guid.NewGuid(), ConditionType = AutomationConditionType.PartyInProgress, ParametersJson = InRoom(location.Id, "ROOM 2"), IsActive = true },
                    new AutomationRuleCondition { Id = Guid.NewGuid(), ConditionType = AutomationConditionType.PartyInProgress, ParametersJson = InRoom(other.Id, "Room 2"), IsActive = true, SortOrder = 1 }
                ]
            });
            ctx.ShowRevisions.Add(new ShowRevision
            {
                Id = Guid.NewGuid(),
                ProjectionProgram = new ProjectionProgram { Id = Guid.NewGuid(), CompanyId = location.CompanyId, Name = "Party show" },
                Scenes =
                [
                    new ShowScene { Id = Guid.NewGuid(), Name = "Here", ConditionsJson = ShowOnly(location.Id, "Room 2") },
                    new ShowScene { Id = Guid.NewGuid(), Name = "There", ConditionsJson = ShowOnly(other.Id, "Room 2") }
                ]
            });
            ctx.DashboardWidgets.Add(new DigitalClockWidget { Type = WidgetType.DigitalClock, Dashboard = new Dashboard { Id = Guid.NewGuid(), CompanyId = location.CompanyId, Name = "Party board" }, ShowConditionsJson = ShowOnly(location.Id, "Room 2") });
            await ctx.SaveChangesAsync();
        }

        Mock<IPartyScheduleProvider> schedule = new();
        Result<PartyRoom> result = await GetService(options, schedule.Object).UpdateRoomAsync(SchedulingTestHelpers.AdminScope, room.Id, "Jungle room", null, ActingUser);

        Assert.IsTrue(result.IsSuccess, result.Error);
        schedule.Verify(x => x.Invalidate(location.Id), Times.Once);

        await using ApplicationDbContext after = new(options);
        CollectionAssert.AreEquivalent(new[] { "Jungle room", "Room 20", null }, await after.PartyBookings.Where(x => x.LocationId == location.Id).Select(x => x.Room).ToListAsync());
        Assert.AreEqual("Room 2", (await after.PartyBookings.SingleAsync(x => x.LocationId == other.Id)).Room, "Another location's room of the same name is a different room.");
        Assert.AreEqual("Jungle room", (await after.Clients.SingleAsync(x => x.Name == "Here")).PartyRoom);
        Assert.AreEqual("Room 2", (await after.Clients.SingleAsync(x => x.Name == "There")).PartyRoom);
        Assert.AreEqual("Jungle room", (await after.AutomationRules.SingleAsync()).PartyRoom);
        CollectionAssert.AreEqual(new[] { InRoom(location.Id, "Jungle room"), InRoom(other.Id, "Room 2") },
            await after.AutomationRuleConditions.OrderBy(x => x.SortOrder).Select(x => x.ParametersJson).ToListAsync());
        Assert.AreEqual(ShowOnly(location.Id, "Jungle room"), (await after.ShowScenes.SingleAsync(x => x.Name == "Here")).ConditionsJson);
        Assert.AreEqual(ShowOnly(other.Id, "Room 2"), (await after.ShowScenes.SingleAsync(x => x.Name == "There")).ConditionsJson);
        Assert.AreEqual(ShowOnly(location.Id, "Jungle room"), (await after.DashboardWidgets.SingleAsync()).ShowConditionsJson);
    }

    [TestMethod]
    public async Task SetRoomAsync_ChangesOnlyTheRoom()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);
        (_, Location other) = await SchedulingTestHelpers.SeedCompanyAsync(options, "Other Co", "Elsewhere");
        PartyBooking booking = Booking(location, null);

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.PartyBookings.Add(booking);
            await ctx.SaveChangesAsync();
        }

        PartyBookingService service = new(SchedulingTestHelpers.GetFactory(options));

        Assert.IsFalse((await service.SetRoomAsync(SchedulingTestHelpers.ManagerScopeFor(other), booking.Id, "Room 9", ActingUser)).IsSuccess);
        Assert.IsTrue((await service.SetRoomAsync(SchedulingTestHelpers.ManagerScopeFor(location), booking.Id, " Room  2", ActingUser)).IsSuccess);

        await using ApplicationDbContext after = new(options);
        PartyBooking saved = await after.PartyBookings.SingleAsync();
        Assert.AreEqual("Room 2", saved.Room);
        Assert.AreEqual(booking.StartUtc, saved.StartUtc);
        Assert.AreEqual("Lily", saved.ChildName);
    }
}
