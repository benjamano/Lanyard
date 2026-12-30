using Lanyard.Application.Services;
using Lanyard.Application.Services.LaserGuns;
using Lanyard.Application.Services.Projection.Bindings;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Enum;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using Lanyard.Tests.Services.GameResults;
using static Lanyard.Tests.Services.LaserGuns.GunNameTestData;

namespace Lanyard.Tests.Services.LaserGuns;

/// <summary>Everywhere a finished game names a gun: by its name where it was played, or its number.</summary>
[TestClass]
public class GunNamesShownTests
{
    // Midday, so a game an hour ago is always today.
    private static readonly DateTime Now = DateTime.UtcNow.Date.AddHours(12);

    private static GameResultPlayerScore Solo(int gun, int score) => new() { Id = Guid.NewGuid(), GunId = gun, Score = score, Accuracy = 50 };

    private static GameResultService Results(GunNameTestData data, HallOfFameCache? cache = null)
    {
        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(data.CreateContext);
        return new GameResultService(factory.Object, data.SystemFactory().Object, cache ?? HallOfFameTestCache.Create(), TimeProvider.System, NullLogger<GameResultService>.Instance);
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
    public async Task RenamingAGun_ShowsOnOldScoresStraightAway()
    {
        GunNameTestData data = await CreateAsync();
        await data.AddAsync(Game(CompanyId, data.RiversideKiosk, Now, Solo(4, 300)), Game(OtherCompanyId, data.OtherCompanyKiosk, Now, Solo(4, 200)));
        HallOfFameCache cache = HallOfFameTestCache.Create();
        GameResultService results = Results(data, cache);
        GunNameService guns = data.Service(hallOfFame: cache);
        Assert.AreEqual("Viper", (await results.GetHallOfFameAsync(HallOfFamePeriod.AllTime, 3, null, CompanyId)).Data!.TopScores.Single().PlayerName);
        List<int> cleared = [];
        cache.Changed += cleared.Add;

        GunNameSheet sheet = (await guns.GetForKioskAsync(data.RiversideKiosk)).Data!;
        Assert.IsTrue((await guns.SaveAsync(data.RiversideKiosk, sheet, sheet.With(4, "Hawk"))).IsSuccess);

        Assert.AreEqual("Hawk", (await results.GetHallOfFameAsync(HallOfFamePeriod.AllTime, 3, null, CompanyId)).Data!.TopScores.Single().PlayerName);
        CollectionAssert.AreEqual(new[] { CompanyId }, cleared);

        // The kiosk settings page saves the names each time, changed or not.
        sheet = (await guns.GetForKioskAsync(data.RiversideKiosk)).Data!;
        Assert.IsTrue((await guns.SaveAsync(data.RiversideKiosk, sheet, sheet)).IsSuccess);
        Assert.HasCount(1, cleared);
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
