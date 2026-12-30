using System.Text.Json;
using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Enum;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Postgres;

// Deleting which games a party played can't be undone, so this compares every column of every party,
// game and score before and after: only the links of parties over 30 days old may go.
[TestClass]
[TestCategory(PostgresTestDatabase.Category)]
public class PostgresPartyLaserGameRetentionTests
{
    private static readonly DateTime Now = new(2027, 3, 1, 9, 0, 0, DateTimeKind.Utc);

    private static async Task<(PartyBooking Party, GameResult Game)> AddAsync(ApplicationDbContext ctx, Location location, Client kiosk, DateTime endUtc, Action<PartyBooking>? change = null)
    {
        PartyBooking party = new()
        {
            Id = Guid.NewGuid(),
            CompanyId = location.CompanyId,
            LocationId = location.Id,
            StartUtc = endUtc.AddHours(-2),
            EndUtc = endUtc,
            ChildName = "Noah",
            ContactName = "Megan",
            ExpectedChildren = 14,
            CreateDate = endUtc.AddDays(-20)
        };
        change?.Invoke(party);
        GameResult game = new()
        {
            Id = Guid.NewGuid(),
            CompanyId = location.CompanyId,
            ClientId = kiosk.Id,
            StartedAtUtc = party.StartUtc,
            PlayedAtUtc = party.StartUtc.AddMinutes(10),
            DurationSeconds = 600,
            PlayerScores = [new GameResultPlayerScore { Id = Guid.NewGuid(), GunId = 1, Team = Team.Red, Score = 100 }, new GameResultPlayerScore { Id = Guid.NewGuid(), GunId = 2, Team = Team.Green, Score = 50 }]
        };
        ctx.AddRange(party, game);
        await ctx.SaveChangesAsync();
        ctx.PartyLaserGames.Add(Link(party, game));
        await ctx.SaveChangesAsync();

        return (party, game);
    }

    private static PartyLaserGame Link(PartyBooking party, GameResult game, bool active = true) =>
        new() { Id = Guid.NewGuid(), CompanyId = party.CompanyId, PartyBookingId = party.Id, GameResultId = game.Id, AddedUtc = game.PlayedAtUtc, IsActive = active };

    private static async Task<(HashSet<Guid> Linked, string Others)> ReadAsync(PostgresTestDatabase db)
    {
        await using ApplicationDbContext ctx = db.CreateContext();
        string others = JsonSerializer.Serialize(await ctx.PartyBookings.AsNoTracking().OrderBy(x => x.Id).ToListAsync())
            + JsonSerializer.Serialize(await ctx.GameResults.AsNoTracking().OrderBy(x => x.Id).ToListAsync())
            + JsonSerializer.Serialize(await ctx.GameResultPlayerScores.AsNoTracking().OrderBy(x => x.Id).ToListAsync());

        return ([.. await ctx.PartyLaserGames.Select(x => x.PartyBookingId).ToListAsync()], others);
    }

    [TestMethod]
    public async Task Purge_DeletesLinksOfPartiesOver30DaysOld_AndNeverAGameOrParty()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        Guid recent, justUnder, justOver, cancelled, elsewhere;

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            Company a = new() { Name = "Company A", IsActive = true }, b = new() { Name = "Company B", IsActive = true };
            Location here = new() { Name = "Here", CompanyId = 0, Company = a, IsActive = true }, there = new() { Name = "There", CompanyId = 0, Company = b, IsActive = false };
            ctx.Locations.AddRange(here, there);
            await ctx.SaveChangesAsync();
            Client kiosk = new() { Id = Guid.NewGuid(), CompanyId = here.CompanyId, Name = "Arena", LocationId = here.Id }, other = new() { Id = Guid.NewGuid(), CompanyId = there.CompanyId, Name = "Arena 2", LocationId = there.Id };
            ctx.Clients.AddRange(kiosk, other);
            await ctx.SaveChangesAsync();

            recent = (await AddAsync(ctx, here, kiosk, Now.AddDays(-2))).Party.Id;
            justUnder = (await AddAsync(ctx, here, kiosk, Now.AddDays(-30).AddMinutes(1))).Party.Id;
            (PartyBooking oldParty, GameResult oldGame) = await AddAsync(ctx, here, kiosk, Now.AddDays(-30).AddMinutes(-1));
            justOver = oldParty.Id;
            cancelled = (await AddAsync(ctx, here, kiosk, Now.AddDays(-31), x => x.Status = PartyBookingStatus.Cancelled)).Party.Id;
            elsewhere = (await AddAsync(ctx, there, other, Now.AddYears(-1))).Party.Id;

            // One staff took off, too.
            ctx.PartyLaserGames.Add(Link(oldParty, oldGame, active: false));
            await ctx.SaveChangesAsync();
        }

        var before = await ReadAsync(db);
        Assert.AreEqual(5, before.Linked.Count);
        PartyLaserGameRetentionHostedService service = new(new SystemDbContextFactory(db.Options), new TestClock(Now), NullLogger<PartyLaserGameRetentionHostedService>.Instance);

        Assert.AreEqual(4, await service.PurgeAsync(CancellationToken.None));

        var after = await ReadAsync(db);
        Assert.AreEqual(before.Others, after.Others, "A party, game or score changed.");
        CollectionAssert.AreEquivalent(new[] { recent, justUnder }, after.Linked.ToArray());
        Assert.IsFalse(new[] { justOver, cancelled, elsewhere }.Any(after.Linked.Contains));
        Assert.AreEqual(0, await service.PurgeAsync(CancellationToken.None), "A second run has nothing left to do.");
    }

    [TestMethod]
    public async Task AGameIsAtAPartyOnce_ButCanBeAddedAgainAfterItsRemoved()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        await using ApplicationDbContext ctx = db.CreateContext();
        Location here = new() { Name = "Here", CompanyId = 0, Company = new Company { Name = "Company A", IsActive = true }, IsActive = true };
        ctx.Locations.Add(here);
        await ctx.SaveChangesAsync();
        Client kiosk = new() { Id = Guid.NewGuid(), CompanyId = here.CompanyId, Name = "Arena", LocationId = here.Id };
        ctx.Clients.Add(kiosk);
        await ctx.SaveChangesAsync();
        (PartyBooking party, GameResult game) = await AddAsync(ctx, here, kiosk, Now);

        ctx.PartyLaserGames.Add(Link(party, game, active: false));
        await ctx.SaveChangesAsync();
        ctx.PartyLaserGames.Add(Link(party, game));

        await Assert.ThrowsExactlyAsync<DbUpdateException>(() => ctx.SaveChangesAsync());
    }

    // Locations that had party settings before the update start on two games, not none.
    [TestMethod]
    public async Task GamesPerParty_DefaultsToTwoInTheDatabase()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        await using ApplicationDbContext ctx = db.CreateContext();

        string? value = await ctx.Database.SqlQueryRaw<string>(
            "SELECT column_default AS \"Value\" FROM information_schema.columns WHERE table_name = 'PartyLocationSettings' AND column_name = 'LaserGamesPerParty'").SingleOrDefaultAsync();

        Assert.AreEqual("2", value);
    }
}
