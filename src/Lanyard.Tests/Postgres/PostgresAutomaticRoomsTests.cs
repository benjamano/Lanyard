using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Postgres;

[TestClass]
[TestCategory(PostgresTestDatabase.Category)]
public class PostgresAutomaticRoomsTests
{
    private static async Task<Location> SeedAsync(ApplicationDbContext ctx)
    {
        DateTime now = DateTime.UtcNow;
        Company company = new() { Name = "Parties", IsActive = true, CreateDate = now, UpdateDate = now };
        ctx.Companies.Add(company);
        await ctx.SaveChangesAsync();

        Location location = new() { CompanyId = company.Id, Name = "Riverside", IsActive = true, CreateDate = now, UpdateDate = now };
        ctx.Locations.Add(location);
        await ctx.SaveChangesAsync();

        return location;
    }

    private static PartyBooking Party(Location location, string type, string? room = null) => new()
    {
        Id = Guid.NewGuid(),
        CompanyId = location.CompanyId,
        LocationId = location.Id,
        PartyType = type,
        Room = room,
        StartUtc = DateTime.UtcNow.Date.AddDays(30).AddHours(11),
        EndUtc = DateTime.UtcNow.Date.AddDays(30).AddHours(13),
        CreateDate = DateTime.UtcNow
    };

    [TestMethod]
    public async Task Migration_CountsEveryRoomSetSoFarAsSomeonesChoice()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        await using ApplicationDbContext ctx = db.CreateContext();
        Location location = await SeedAsync(ctx);
        PartyBooking inRoom = Party(location, "Play", "Party Room 1");
        PartyBooking blank = Party(location, "Play", " ");
        PartyBooking none = Party(location, "Play");
        ctx.PartyBookings.AddRange(inRoom, blank, none);
        ctx.PartyLocationSettings.Add(new PartyLocationSettings { LocationId = location.Id, UpdateDate = DateTime.UtcNow });
        await ctx.SaveChangesAsync();

        List<string> all = [.. ctx.Database.GetMigrations()];
        IMigrator migrator = ctx.GetService<IMigrator>();
        await migrator.MigrateAsync(all[all.FindIndex(x => x.EndsWith("_AddAutomaticPartyRooms", StringComparison.Ordinal)) - 1]);
        await migrator.MigrateAsync();

        Dictionary<Guid, PartyRoomSource> sources = await ctx.PartyBookings.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.RoomSource);

        Assert.AreEqual(PartyRoomSource.Person, sources[inRoom.Id]);
        Assert.AreEqual(PartyRoomSource.NotChosen, sources[blank.Id]);
        Assert.AreEqual(PartyRoomSource.NotChosen, sources[none.Id]);

        PartyLocationSettings settings = await ctx.PartyLocationSettings.AsNoTracking().SingleAsync();
        Assert.IsFalse(settings.AutoRoomEnabled);
        Assert.AreEqual(30, settings.AutoRoomClearMinutes);
    }

    private static PartyRoomAssigner Assigner() => new(TimeProvider.System, NullLogger<PartyRoomAssigner>.Instance);

    private static async Task<Location> SwitchOnAsync(ApplicationDbContext ctx)
    {
        Location location = await SeedAsync(ctx);
        PartyRoom two = new() { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Party Room 2", SortOrder = 1, CreateDate = DateTime.UtcNow };
        PartyRoom one = new() { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Party Room 1", CreateDate = DateTime.UtcNow };
        ctx.PartyRooms.AddRange(one, two);
        ctx.PartyLocationSettings.Add(new PartyLocationSettings { Id = Guid.NewGuid(), LocationId = location.Id, AutoRoomEnabled = true, UpdateDate = DateTime.UtcNow });
        ctx.PartyRoomRules.Add(new PartyRoomRule { CompanyId = location.CompanyId, LocationId = location.Id, Words = "laser", RoomIds = [two.Id, one.Id], UpdateDate = DateTime.UtcNow });
        await ctx.SaveChangesAsync();

        return location;
    }

    private static Task SaveAsync(ApplicationDbContext ctx, PartyBooking party) =>
        Assigner().SaveAsync(ctx, [new PartyRoomDays(party.LocationId, [RotaTime.LocalDate(party.StartUtc)])]);

    [TestMethod]
    public async Task Save_SeesSavedAndUnsavedPartiesTogether()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        PartyBooking saved, added;

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            Location location = await SwitchOnAsync(ctx);
            saved = Party(location, "Laser + Play");
            added = Party(location, "Laser + Play");
            ctx.PartyBookings.Add(saved);
            await ctx.SaveChangesAsync();
        }

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ctx.PartyBookings.Add(added);
            await SaveAsync(ctx, added);
        }

        await using ApplicationDbContext after = db.CreateContext();
        Assert.AreEqual("Party Room 2", (await after.PartyBookings.SingleAsync(x => x.Id == saved.Id)).Room);
        Assert.AreEqual("Party Room 1", (await after.PartyBookings.SingleAsync(x => x.Id == added.Id)).Room);
    }

    [TestMethod]
    public async Task ChangingARoomsNameAndSizeTogether_MovesTheParties_AsThePreviewSaid()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        PartyBooking big, small;
        Guid two;

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            Location location = await SwitchOnAsync(ctx);
            (big, small) = (Party(location, "Laser"), Party(location, "Laser"));
            (big.ExpectedChildren, small.ExpectedChildren) = (30, 10);
            ctx.PartyBookings.AddRange(big, small);
            await SaveAsync(ctx, big);
            two = (await ctx.PartyRooms.SingleAsync(x => x.Name == "Party Room 2")).Id;
        }

        PartyRoomService rooms = new(SchedulingTestHelpers.GetFactory(db.Options), roomAssigner: Assigner());
        List<AutoRoomChange> moves = (await rooms.PreviewSizeAsync(SchedulingTestHelpers.AdminScope, two, 20)).Data!;
        Result<PartyRoom> saved = await rooms.UpdateRoomAsync(SchedulingTestHelpers.AdminScope, two, "Laser room", 20, "someone");
        Assert.IsTrue(saved.IsSuccess, saved.Error);

        await using ApplicationDbContext after = db.CreateContext();
        Assert.AreEqual("Party Room 1", (await after.PartyBookings.SingleAsync(x => x.Id == big.Id)).Room);
        Assert.AreEqual("Laser room", (await after.PartyBookings.SingleAsync(x => x.Id == small.Id)).Room);
        Assert.IsTrue(moves.Any(x => x.Id == big.Id && x.To == "Party Room 1"));
        Assert.AreEqual(20, (await after.PartyRooms.SingleAsync(x => x.Id == two)).MaxChildren);
        Assert.AreEqual(0, (await rooms.PreviewSizeAsync(SchedulingTestHelpers.AdminScope, two, 20)).Data!.Count);
    }

    // One save is held until the other is waiting for it, so they overlap every time.
    [TestMethod]
    public async Task Save_TwoAtOnceDoNotShareARoom()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        await using ApplicationDbContext first = db.CreateContext();
        Location location = await SwitchOnAsync(first);
        PartyBooking a = Party(location, "Laser + Play");
        PartyBooking b = Party(location, "Laser + Play");
        HeldSave held = new();

        await using ApplicationDbContext second = new(new DbContextOptionsBuilder<ApplicationDbContext>(db.Options).AddInterceptors(held).Options);
        second.PartyBookings.Add(b);
        Task secondSave = SaveAsync(second, b);
        await held.Reached;

        first.PartyBookings.Add(a);
        Task firstSave = SaveAsync(first, a);
        await Task.WhenAny(firstSave, Task.Delay(TimeSpan.FromSeconds(1)));
        Assert.IsFalse(firstSave.IsCompleted, "it waits its turn");

        held.Release();
        await Task.WhenAll(firstSave, secondSave);

        await using ApplicationDbContext after = db.CreateContext();
        Assert.AreEqual("Party Room 2", (await after.PartyBookings.SingleAsync(x => x.Id == b.Id)).Room);
        Assert.AreEqual("Party Room 1", (await after.PartyBookings.SingleAsync(x => x.Id == a.Id)).Room);
    }

    [TestMethod]
    public async Task Save_KeepsARoomSomeoneChoseAfterThePartyWasLoaded()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        await using ApplicationDbContext import = db.CreateContext();
        PartyBooking party = Party(await SwitchOnAsync(import), "Laser + Play");
        import.PartyBookings.Add(party);
        await SaveAsync(import, party);
        Assert.AreEqual("Party Room 2", party.Room);

        await using (ApplicationDbContext manager = db.CreateContext())
        {
            PartyBooking same = await manager.PartyBookings.SingleAsync(x => x.Id == party.Id);
            (same.Room, same.RoomSource) = ("Party Room 1", PartyRoomSource.Person);
            await SaveAsync(manager, same);
        }

        party.ContactName = "Changed by the import";
        party.StartUtc = party.StartUtc.AddMinutes(30);
        await SaveAsync(import, party);

        await using ApplicationDbContext after = db.CreateContext();
        PartyBooking saved = await after.PartyBookings.SingleAsync(x => x.Id == party.Id);
        Assert.AreEqual("Party Room 1", saved.Room);
        Assert.AreEqual(PartyRoomSource.Person, saved.RoomSource);
        Assert.AreEqual("Changed by the import", saved.ContactName);
    }

    private sealed class HeldSave : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => _reached.Task;

        public void Release() => _released.TrySetResult();

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            _reached.TrySetResult();
            await _released.Task.WaitAsync(cancellationToken);

            return result;
        }
    }
}
