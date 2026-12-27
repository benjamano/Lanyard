using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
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
        await ctx.SaveChangesAsync();

        List<string> all = [.. ctx.Database.GetMigrations()];
        IMigrator migrator = ctx.GetService<IMigrator>();
        await migrator.MigrateAsync(all[all.FindIndex(x => x.EndsWith("_AddAutomaticPartyRooms", StringComparison.Ordinal)) - 1]);
        await migrator.MigrateAsync();

        Dictionary<Guid, PartyRoomSource> sources = await ctx.PartyBookings.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.RoomSource);

        Assert.AreEqual(PartyRoomSource.Person, sources[inRoom.Id]);
        Assert.AreEqual(PartyRoomSource.NotChosen, sources[blank.Id]);
        Assert.AreEqual(PartyRoomSource.NotChosen, sources[none.Id]);
    }

    [TestMethod]
    public async Task Assigner_SeesSavedAndUnsavedPartiesTogether()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        PartyBooking saved, added;

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            Location location = await SeedAsync(ctx);
            PartyRoom two = new() { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Party Room 2", SortOrder = 1, CreateDate = DateTime.UtcNow };
            ctx.PartyRooms.AddRange(new PartyRoom { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Party Room 1", CreateDate = DateTime.UtcNow }, two);
            ctx.PartyLocationSettings.Add(new PartyLocationSettings { Id = Guid.NewGuid(), LocationId = location.Id, AutoRoomEnabled = true, AutoRoomWords = "laser", AutoRoomId = two.Id, UpdateDate = DateTime.UtcNow });
            saved = Party(location, "Laser + Play");
            added = Party(location, "Laser + Play");
            ctx.PartyBookings.Add(saved);
            await ctx.SaveChangesAsync();
        }

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            ctx.PartyBookings.Add(added);
            await new PartyRoomAssigner(TimeProvider.System, NullLogger<PartyRoomAssigner>.Instance)
                .ApplyAsync(ctx, saved.LocationId, [RotaTime.LocalDate(saved.StartUtc)]);
            await ctx.SaveChangesAsync();
        }

        await using ApplicationDbContext after = db.CreateContext();
        Assert.AreEqual("Party Room 2", (await after.PartyBookings.SingleAsync(x => x.Id == saved.Id)).Room);
        Assert.AreEqual("Party Room 1", (await after.PartyBookings.SingleAsync(x => x.Id == added.Id)).Room);
    }
}
