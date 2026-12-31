using Lanyard.Application.Services;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Enum;
using Lanyard.Tests.Services.GameResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Postgres;

// The Hall of Fame and game history queries on Postgres. The team totals query is the riskiest
// translation in the app: a per-game distinct-team subquery inside a GroupBy with a distinct count.
[TestClass]
[TestCategory(PostgresTestDatabase.Category)]
public class PostgresGameResultQueryTests
{
    private sealed record Seeded(int CompanyA, int CompanyB, Guid KioskA, Guid KioskB);

    private static GameResultService GetService(PostgresTestDatabase db)
    {
        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(db.CreateContext);

        return new GameResultService(factory.Object, new SystemDbContextFactory(db.Options), HallOfFameTestCache.Create(), TimeProvider.System, NullLogger<GameResultService>.Instance);
    }

    private static GameResultPlayerScore Player(int gunId, int score, Team? team, int accuracy = 50) => new()
    {
        Id = Guid.NewGuid(),
        GunId = gunId,
        PlayerName = $"Gun {gunId}",
        Score = score,
        Accuracy = accuracy,
        Team = team
    };

    private static GameResult Game(int companyId, Guid clientId, DateTime playedAtUtc, GameMode? mode, params GameResultPlayerScore[] players) => new()
    {
        Id = Guid.NewGuid(),
        CompanyId = companyId,
        ClientId = clientId,
        PlayedAtUtc = playedAtUtc,
        StartedAtUtc = playedAtUtc.AddMinutes(-10),
        DurationSeconds = 600,
        GameMode = mode,
        PlayerScores = [.. players]
    };

    private static async Task<Seeded> SeedCompaniesAsync(PostgresTestDatabase db)
    {
        await using ApplicationDbContext ctx = db.CreateContext();
        DateTime now = DateTime.UtcNow;

        Company a = new() { Name = "Company A", IsActive = true, CreateDate = now, UpdateDate = now };
        Company b = new() { Name = "Company B", IsActive = true, CreateDate = now, UpdateDate = now };
        ctx.Companies.AddRange(a, b);
        await ctx.SaveChangesAsync();

        Client kioskA = new() { Id = Guid.NewGuid(), Name = "Arena A", CompanyId = a.Id, CreateDate = now };
        Client kioskB = new() { Id = Guid.NewGuid(), Name = "Arena B", CompanyId = b.Id, CreateDate = now };
        ctx.Clients.AddRange(kioskA, kioskB);
        await ctx.SaveChangesAsync();

        return new Seeded(a.Id, b.Id, kioskA.Id, kioskB.Id);
    }

    private static async Task AddGamesAsync(PostgresTestDatabase db, params GameResult[] games)
    {
        await using ApplicationDbContext ctx = db.CreateContext();
        ctx.GameResults.AddRange(games);
        await ctx.SaveChangesAsync();
    }

    [TestMethod]
    public async Task TeamTotals_SumTeamGames_SkipSoloAndOneTeamGames_AndStayInTheCompany()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        Seeded s = await SeedCompaniesAsync(db);
        DateTime now = DateTime.UtcNow;

        await AddGamesAsync(db,
            // Counted: two team games.
            Game(s.CompanyA, s.KioskA, now.AddHours(-1), GameMode.StandardTeam, Player(1, 100, Team.Red), Player(2, 50, Team.Red), Player(3, 80, Team.Green)),
            Game(s.CompanyA, s.KioskA, now.AddHours(-2), null, Player(1, 10, Team.Red), Player(3, 300, Team.Green)),
            // Not counted: a solo mode, even with teams recorded.
            Game(s.CompanyA, s.KioskA, now.AddHours(-3), GameMode.StandardSolo, Player(1, 999, Team.Red), Player(3, 999, Team.Green)),
            // Not counted: everyone on one team.
            Game(s.CompanyA, s.KioskA, now.AddHours(-4), GameMode.StandardTeam, Player(1, 999, Team.Red), Player(2, 999, Team.Red)),
            // Not counted: another company.
            Game(s.CompanyB, s.KioskB, now.AddHours(-1), GameMode.StandardTeam, Player(1, 5000, Team.Red), Player(2, 5000, Team.Green)));

        Result<IReadOnlyList<HallOfFameTeamTotalDTO>> result = await GetService(db).GetTopTeamTotalsAsync(HallOfFamePeriod.AllTime, null, s.CompanyA);

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.IsNotNull(result.Data);
        Assert.HasCount(2, result.Data);

        Assert.AreEqual(Team.Green, result.Data[0].Team);
        Assert.AreEqual(380, result.Data[0].TotalScore);
        Assert.AreEqual(2, result.Data[0].GameCount);

        Assert.AreEqual(Team.Red, result.Data[1].Team);
        Assert.AreEqual(160, result.Data[1].TotalScore);
        Assert.AreEqual(2, result.Data[1].GameCount);
    }

    [TestMethod]
    public async Task TopScoresAndAccuracy_OrderAndBreakTies_WithinThePeriod()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        Seeded s = await SeedCompaniesAsync(db);
        DateTime now = DateTime.UtcNow;

        // Just inside this month, so the test can't straddle a month boundary.
        DateTime thisMonth = HallOfFamePeriod.ThisMonth.ToUtcLowerBound(DateTime.UtcNow)!.Value.AddMinutes(1);

        await AddGamesAsync(db,
            Game(s.CompanyA, s.KioskA, thisMonth, GameMode.StandardTeam,
                Player(1, 200, Team.Red, accuracy: 40), Player(2, 200, Team.Green, accuracy: 70), Player(3, 150, Team.Green, accuracy: 90)),
            // Far outside "this month", so only All time sees it.
            Game(s.CompanyA, s.KioskA, now.AddYears(-1), GameMode.StandardTeam, Player(9, 10_000, Team.Red, accuracy: 100), Player(8, 1, Team.Green)));

        GameResultService service = GetService(db);

        Result<IReadOnlyList<HallOfFameEntryDTO>> scores = await service.GetTopScoresAsync(HallOfFamePeriod.ThisMonth, 3, s.KioskA, s.CompanyA);
        Assert.IsTrue(scores.IsSuccess, scores.Error);
        // Equal scores break on accuracy.
        CollectionAssert.AreEqual(new[] { 2, 1, 3 }, scores.Data!.Select(x => x.GunId).ToArray());

        Result<IReadOnlyList<HallOfFameEntryDTO>> accuracy = await service.GetTopAccuracyAsync(HallOfFamePeriod.ThisMonth, 2, s.KioskA, s.CompanyA);
        Assert.IsTrue(accuracy.IsSuccess, accuracy.Error);
        CollectionAssert.AreEqual(new[] { 3, 2 }, accuracy.Data!.Select(x => x.GunId).ToArray());

        Result<IReadOnlyList<HallOfFameEntryDTO>> allTime = await service.GetTopScoresAsync(HallOfFamePeriod.AllTime, 1, null, s.CompanyA);
        Assert.IsTrue(allTime.IsSuccess, allTime.Error);
        Assert.AreEqual(9, allTime.Data!.Single().GunId);
    }

    [TestMethod]
    public async Task RecentGames_NewestFirst_ForOneKiosk_WithWinners()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        Seeded s = await SeedCompaniesAsync(db);
        DateTime now = DateTime.UtcNow;

        await AddGamesAsync(db,
            Game(s.CompanyA, s.KioskA, now.AddHours(-2), GameMode.StandardTeam, Player(1, 10, Team.Red), Player(2, 20, Team.Green)),
            Game(s.CompanyA, s.KioskA, now.AddHours(-1), GameMode.StandardTeam, Player(1, 50, Team.Red), Player(2, 20, Team.Green)),
            Game(s.CompanyA, s.KioskA, now.AddHours(-3), GameMode.StandardTeam, Player(1, 5, Team.Red), Player(2, 5, Team.Green)),
            Game(s.CompanyB, s.KioskB, now, GameMode.StandardTeam, Player(1, 99, Team.Red), Player(2, 1, Team.Green)));

        Result<IReadOnlyList<RecentGameDTO>> result = await GetService(db).GetRecentGamesAsync(s.KioskA, 2, s.CompanyA);

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.IsNotNull(result.Data);
        Assert.HasCount(2, result.Data);
        Assert.AreEqual(Team.Red, result.Data[0].WinningTeam);
        Assert.AreEqual(Team.Green, result.Data[1].WinningTeam);
    }
}
