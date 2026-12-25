using Lanyard.Application.Services;
using Lanyard.Application.Services.Projection.Bindings;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Enum;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using static Lanyard.Tests.Services.LaserGuns.GunNameTestData;

namespace Lanyard.Tests.Services.LaserGuns;

/// <summary>Everywhere a finished game names a gun: by its name where it was played, or its number.</summary>
[TestClass]
public class GunNamesShownTests
{
    // Midday, so a game an hour ago is always today.
    private static readonly DateTime Now = DateTime.UtcNow.Date.AddHours(12);

    private static GameResultPlayerScore Solo(int gun, int score) => new() { Id = Guid.NewGuid(), GunId = gun, Score = score, Accuracy = 50 };

    private static GameResultService Results(GunNameTestData data)
    {
        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(data.CreateContext);
        return new GameResultService(factory.Object, NullLogger<GameResultService>.Instance);
    }

    [TestMethod]
    public async Task HallOfFame_NamesEachGunByWhereItPlayed_AndByItsNameNow()
    {
        GunNameTestData data = await CreateAsync();
        await data.AddAsync(
            Game(CompanyId, data.RiversideKiosk, Now, Solo(4, 300), Solo(5, 100)),
            Game(CompanyId, data.HarbourKiosk, Now, Solo(4, 200)));
        await data.RenameAsync(Riverside, 4, "Hawk");

        List<HallOfFameEntryDTO> top = [.. (await Results(data).GetTopScoresAsync(HallOfFamePeriod.AllTime, 10, null, CompanyId)).Data!];

        CollectionAssert.AreEqual(new[] { "Hawk", "Cobra", "Gun 5" }, top.Select(x => GunLabel.For(x.GunId, x.PlayerName)).ToArray());
    }

    [TestMethod]
    public async Task PastGames_NameTheWinner()
    {
        GunNameTestData data = await CreateAsync();
        await data.AddAsync(
            Game(CompanyId, data.RiversideKiosk, Now, Solo(4, 300), Solo(5, 100)),
            Game(CompanyId, data.RiversideKiosk, Now.AddHours(-1), Solo(4, 100), Solo(5, 300)));

        IReadOnlyList<RecentGameDTO> games = (await Results(data).GetRecentGamesAsync(data.RiversideKiosk, 5, CompanyId)).Data!;

        CollectionAssert.AreEqual(new[] { "Viper", null }, games.Select(x => x.WinningGunName).ToArray());
    }

    [TestMethod]
    public async Task ShowText_NamesTheLastWinner_AndTheTopScore()
    {
        GunNameTestData data = await CreateAsync();
        await data.AddAsync(Game(CompanyId, data.RiversideKiosk, Now.AddHours(-1), Solo(4, 300), Solo(5, 100)));
        ProjectionBindingContext context = new(CompanyId, Riverside, data.RiversideKiosk, Now);

        string? winner = (await new LastGameWinnerBindingSource(data.SystemFactory().Object).ResolveAsync(context, CancellationToken.None)).Data;
        string? top = (await new TopScoreTodayBindingSource(data.SystemFactory().Object).ResolveAsync(context, CancellationToken.None)).Data;

        StringAssert.StartsWith(winner, "Viper ");
        Assert.AreEqual("Today's top score: Viper – 300", top);
    }
}
