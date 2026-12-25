using Lanyard.Application.Services;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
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
    private readonly Guid _kiosk = Guid.NewGuid();
    private DbContextOptions<ApplicationDbContext> _options = null!;
    private GameResultService _service = null!;

    [TestInitialize]
    public void SetUp()
    {
        _options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(_options));

        _service = new GameResultService(factory.Object, NullLogger<GameResultService>.Instance);
    }

    private async Task<Guid> SaveGameAsync(TimeSpan ago, Guid? kiosk = null)
    {
        await using ApplicationDbContext ctx = new(_options);

        GameResult game = new()
        {
            Id = Guid.NewGuid(),
            CompanyId = ApplicationDbContext.SeedPlay2DayCompanyId,
            ClientId = kiosk ?? _kiosk,
            PlayedAtUtc = DateTime.UtcNow - ago,
            DurationSeconds = 600,
            PlayerScores =
            [
                new GameResultPlayerScore { Id = Guid.NewGuid(), GunId = 5, Score = 300, Accuracy = 20, Team = Team.Red },
                new GameResultPlayerScore { Id = Guid.NewGuid(), GunId = 6, Score = 310, Accuracy = 25, Team = Team.Green }
            ]
        };

        ctx.GameResults.Add(game);
        await ctx.SaveChangesAsync();

        return game.Id;
    }

    private Task<Result<bool>> LateAsync(params (int Gun, int Score)[] scores) => _service.UpdateLateScoresAsync(_kiosk, new LaserGameStatusDTO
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

        Result<bool> result = await LateAsync((5, 350), (6, 310), (7, 90));

        Assert.IsTrue(result.IsSuccess);
        Assert.IsTrue(result.Data);
        Dictionary<int, int> scores = await ScoresAsync(game);
        Assert.HasCount(3, scores);
        Assert.AreEqual(350, scores[5]);
        Assert.AreEqual(310, scores[6]);
        Assert.AreEqual(90, scores[7]);
    }

    [TestMethod]
    public async Task OnlyTheLatestGameIsCorrected_AndOnlyOnThatKiosk()
    {
        Guid older = await SaveGameAsync(TimeSpan.FromSeconds(20));
        Guid elsewhere = await SaveGameAsync(TimeSpan.Zero, Guid.NewGuid());
        Guid latest = await SaveGameAsync(TimeSpan.FromSeconds(2));

        await LateAsync((5, 350));

        Assert.AreEqual(350, (await ScoresAsync(latest))[5]);
        Assert.AreEqual(300, (await ScoresAsync(older))[5]);
        Assert.AreEqual(300, (await ScoresAsync(elsewhere))[5]);
    }

    [TestMethod]
    public async Task AGameThatEndedAWhileAgo_IsLeftAlone()
    {
        Guid game = await SaveGameAsync(TimeSpan.FromMinutes(1));

        Result<bool> result = await LateAsync((5, 350));

        Assert.IsTrue(result.IsSuccess);
        Assert.IsFalse(result.Data);
        Assert.AreEqual(300, (await ScoresAsync(game))[5]);
    }

    [TestMethod]
    public async Task GunsBeingResetToZero_DontWipeTheirScores()
    {
        Guid game = await SaveGameAsync(TimeSpan.FromSeconds(1));

        Result<bool> result = await LateAsync((5, 0), (6, 310), (7, 0));

        Assert.IsTrue(result.IsSuccess);
        Dictionary<int, int> scores = await ScoresAsync(game);
        Assert.AreEqual(300, scores[5]);
        Assert.IsFalse(scores.ContainsKey(7));
    }
}
