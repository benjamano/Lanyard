using Lanyard.Application.Services;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.GameResults;

/// <summary>
/// The last scores of a game can arrive just after its end, when it has already been saved. They
/// correct the saved game, so everything read from it agrees with the arena's TV.
/// </summary>
[TestClass]
public class GameResultServiceLateScoresTests
{
    private DbContextOptions<ApplicationDbContext> _options = null!;
    private readonly HallOfFameCache _hallOfFame = HallOfFameTestCache.Create();
    private GameResultService _service = null!;

    [TestInitialize]
    public void SetUp()
    {
        _options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(_options));

        _service = new GameResultService(factory.Object, new SystemDbContextFactory(_options), _hallOfFame, TimeProvider.System, NullLogger<GameResultService>.Instance);
    }

    private async Task<Guid> SaveGameAsync(TimeSpan ago, int scoreOfGunSix = 310)
    {
        await using ApplicationDbContext ctx = new(_options);

        GameResult game = new()
        {
            Id = Guid.NewGuid(),
            CompanyId = ApplicationDbContext.SeedPlay2DayCompanyId,
            ClientId = Guid.NewGuid(),
            PlayedAtUtc = DateTime.UtcNow - ago,
            DurationSeconds = 600,
            PlayerScores =
            [
                new GameResultPlayerScore { Id = Guid.NewGuid(), GunId = 5, Score = 300, Accuracy = 20, Team = Team.Red },
                new GameResultPlayerScore { Id = Guid.NewGuid(), GunId = 6, Score = scoreOfGunSix, Accuracy = 25, Team = Team.Green }
            ]
        };

        ctx.GameResults.Add(game);
        await ctx.SaveChangesAsync();

        return game.Id;
    }

    private Task<Result<bool>> LateAsync(Guid game, params (int Gun, int Score)[] scores) => _service.UpdateLateScoresAsync(game, new LaserGameStatusDTO
    {
        Status = GameStatus.NotStarted,
        PlayerScores = [.. scores.Select(x => new PlayerScoreDTO { GunId = x.Gun, Score = x.Score, Accuracy = 40, Team = Team.Red })]
    });

    private async Task<Dictionary<int, int>> ScoresAsync(Guid gameId)
    {
        await using ApplicationDbContext ctx = new(_options);

        return await ctx.GameResultPlayerScores.Where(x => x.GameResultId == gameId).ToDictionaryAsync(x => x.GunId, x => x.Score);
    }

    [TestMethod]
    public async Task LateScores_ReplaceTheSavedOnes_AndAddAGunThatWasMissing()
    {
        Guid game = await SaveGameAsync(TimeSpan.FromSeconds(1));

        Result<bool> result = await LateAsync(game, (5, 350), (6, 310), (7, 90));

        Assert.IsTrue(result.IsSuccess);
        Assert.IsTrue(result.Data);
        Dictionary<int, int> scores = await ScoresAsync(game);
        Assert.HasCount(3, scores);
        Assert.AreEqual(350, scores[5]);
        Assert.AreEqual(310, scores[6]);
        Assert.AreEqual(90, scores[7]);
    }

    [TestMethod]
    public async Task LateScores_ShowInTheHallOfFameStraightAway()
    {
        Guid game = await SaveGameAsync(TimeSpan.FromSeconds(1));
        async Task<int> BestAsync() => (await _service.GetHallOfFameAsync(HallOfFamePeriod.AllTime, 3, null, ApplicationDbContext.SeedPlay2DayCompanyId)).Data!.TopScores[0].Score;
        Assert.AreEqual(310, await BestAsync());
        List<int> cleared = [];
        _hallOfFame.Changed += cleared.Add;

        await LateAsync(game, (5, 350));

        Assert.AreEqual(350, await BestAsync());
        CollectionAssert.AreEqual(new[] { ApplicationDbContext.SeedPlay2DayCompanyId }, cleared);

        await LateAsync(game, (5, 0));
        Assert.HasCount(1, cleared, "Nothing was saved.");
    }

    [TestMethod]
    public async Task OnlyThatGameIsCorrected()
    {
        Guid game = await SaveGameAsync(TimeSpan.FromSeconds(20));
        Guid newer = await SaveGameAsync(TimeSpan.FromSeconds(2));

        await LateAsync(game, (5, 350));

        Assert.AreEqual(350, (await ScoresAsync(game))[5]);
        Assert.AreEqual(300, (await ScoresAsync(newer))[5]);
    }

    [TestMethod]
    public async Task AGunSavedWithNoScore_KeepsItsAccuracy_WhenTheBoxClearsItself()
    {
        Guid game = await SaveGameAsync(TimeSpan.FromSeconds(1), scoreOfGunSix: 0);

        await LateAsync(game, (6, 0));

        await using ApplicationDbContext ctx = new(_options);
        Assert.AreEqual(25, (await ctx.GameResultPlayerScores.SingleAsync(x => x.GameResultId == game && x.GunId == 6)).Accuracy);
    }

    [TestMethod]
    public async Task AGameThatEndedAWhileAgo_IsLeftAlone()
    {
        Guid game = await SaveGameAsync(TimeSpan.FromMinutes(1));

        Result<bool> result = await LateAsync(game, (5, 350));

        Assert.IsTrue(result.IsSuccess);
        Assert.IsFalse(result.Data);
        Assert.AreEqual(300, (await ScoresAsync(game))[5]);
    }

    [TestMethod]
    public async Task GunsBeingResetToZero_DontWipeTheirScores()
    {
        Guid game = await SaveGameAsync(TimeSpan.FromSeconds(1));

        Result<bool> result = await LateAsync(game, (5, 0), (6, 310), (7, 0));

        Assert.IsTrue(result.IsSuccess);
        Dictionary<int, int> scores = await ScoresAsync(game);
        Assert.AreEqual(300, scores[5]);
        Assert.IsFalse(scores.ContainsKey(7));
    }
}
