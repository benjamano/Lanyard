using Lanyard.Application.Services;
using Lanyard.Application.Services.Features;
using Lanyard.Application.Services.LaserGames;
using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Tests.Services.GameResults;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.LaserGames;

[TestClass]
public class LaserGameShareServiceTests
{
    private const int CompanyId = 1;
    private const int LocationId = 7;

    private readonly Guid _clientId = Guid.NewGuid();
    private readonly DbContextOptions<ApplicationDbContext> _options = SchedulingTestHelpers.GetInMemoryOptions();

    private LaserGameShareService Service()
    {
        Mock<ICompanyLocationService> company = new();
        company.Setup(x => x.GetCompanyBrandingAsync(CompanyId)).ReturnsAsync(Result<CompanyBrandingInfo>.Ok(new CompanyBrandingInfo(CompanyId, "Starlight", null, null, null)));

        return new LaserGameShareService(new SystemDbContextFactory(_options), company.Object, NullLogger<LaserGameShareService>.Instance);
    }

    private async Task SetUpKioskAsync(bool isOn)
    {
        await using ApplicationDbContext ctx = new(_options);
        ctx.Companies.Add(new Company { Id = CompanyId, Name = "Starlight", IsActive = true });
        ctx.Locations.Add(new Location { Id = LocationId, Name = "Riverside", CompanyId = CompanyId, IsActive = true });
        ctx.Clients.Add(new Client { Id = _clientId, Name = "Arena", CompanyId = CompanyId, LocationId = LocationId });
        ctx.LocationFeatureSettings.Add(new LocationFeatureSetting { LocationId = LocationId, Feature = CompanyFeature.PhoneResults, IsEnabled = isOn });
        await ctx.SaveChangesAsync();
    }

    private async Task SwitchAsync(bool isOn)
    {
        await using ApplicationDbContext ctx = new(_options);
        (await ctx.LocationFeatureSettings.SingleAsync()).IsEnabled = isOn;
        await ctx.SaveChangesAsync();
    }

    private async Task<GameResult> RecordAsync(params PlayerScoreDTO[] players)
    {
        GameResultService results = new(SchedulingTestHelpers.GetFactory(_options), new SystemDbContextFactory(_options), HallOfFameTestCache.Create(), TimeProvider.System, NullLogger<GameResultService>.Instance);
        Result<Guid?> saved = await results.RecordCompletedGameAsync(_clientId, new LaserGameStatusDTO { TotalTimeSeconds = 600, GameMode = GameMode.FastTeam, PlayerScores = [.. players] });

        await using ApplicationDbContext ctx = new(_options);
        return await ctx.GameResults.SingleAsync(x => x.Id == saved.Data);
    }

    private static PlayerScoreDTO Gun(int id, int score, Team team) => new() { GunId = id, Score = score, Accuracy = 30 + id, Team = team };

    [TestMethod]
    public async Task ASharedGame_ShowsEveryGunAsTheArenaScreenDoes()
    {
        await SetUpKioskAsync(isOn: true);
        GameResult game = await RecordAsync(Gun(1, 400, Team.Red), Gun(2, 900, Team.Green), Gun(3, 400, Team.Red));

        SharedGame shared = (await Service().GetGameAsync(game.ShareToken!)).Data!;

        Assert.AreEqual("Starlight", shared.Venue);
        Assert.AreEqual("Green won", shared.Result);
        Assert.AreEqual((800, 900), (shared.Red, shared.Green));
        Assert.AreEqual(new SharedGamePlayer(2, "Gun 2", "green", 1, 900, 32), shared.Players[0]);
        CollectionAssert.AreEqual(new[] { 1, 2, 2 }, shared.Players.Select(x => x.Place).ToArray());
    }

    [TestMethod]
    public async Task WithPhoneResultsOff_AGameNeverGetsALink()
    {
        await SetUpKioskAsync(isOn: false);
        GameResult game = await RecordAsync(Gun(1, 400, Team.Red));

        Assert.IsNull(game.ShareToken);
        await SwitchAsync(true);
        Assert.IsNull((await Service().GetLinkAsync(game.Id, CompanyId)).Data);
    }

    [TestMethod]
    public async Task SwitchingPhoneResultsOff_StopsLinksAlreadyOut()
    {
        await SetUpKioskAsync(isOn: true);
        GameResult game = await RecordAsync(Gun(1, 400, Team.Red));
        Assert.IsNotNull((await Service().GetLinkAsync(game.Id, CompanyId)).Data);

        await SwitchAsync(false);

        Assert.IsNull((await Service().GetGameAsync(game.ShareToken!)).Data);
        Assert.IsNull((await Service().GetLinkAsync(game.Id, CompanyId)).Data);
    }

    [TestMethod]
    public async Task ClosingALocation_StopsItsLinks()
    {
        await SetUpKioskAsync(isOn: true);
        GameResult game = await RecordAsync(Gun(1, 400, Team.Red));

        await using (ApplicationDbContext ctx = new(_options))
        {
            (await ctx.Locations.SingleAsync()).IsActive = false;
            await ctx.SaveChangesAsync();
        }

        Assert.IsNull((await Service().GetGameAsync(game.ShareToken!)).Data);
    }

    [TestMethod]
    public async Task AMovedKiosk_LeavesItsOldGamesUnderTheSwitchWhereTheyWerePlayed()
    {
        await SetUpKioskAsync(isOn: true);
        GameResult game = await RecordAsync(Gun(1, 400, Team.Red));

        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.Locations.Add(new Location { Id = 8, Name = "Hillside", CompanyId = CompanyId, IsActive = true });
            (await ctx.Clients.SingleAsync()).LocationId = 8;
            await ctx.SaveChangesAsync();
        }

        Assert.IsNotNull((await Service().GetGameAsync(game.ShareToken!)).Data, "Still on where it was played.");

        await using (ApplicationDbContext ctx = new(_options))
        {
            (await ctx.LocationFeatureSettings.SingleAsync()).IsEnabled = false;
            ctx.LocationFeatureSettings.Add(new LocationFeatureSetting { LocationId = 8, Feature = CompanyFeature.PhoneResults, IsEnabled = true });
            await ctx.SaveChangesAsync();
        }

        Assert.IsNull((await Service().GetGameAsync(game.ShareToken!)).Data);
    }

    [TestMethod]
    public async Task ALink_EndsAfterTwelveMonths_AndBelongsToOneCompany()
    {
        await SetUpKioskAsync(isOn: true);
        GameResult game = await RecordAsync(Gun(1, 400, Team.Red));

        Assert.IsNull((await Service().GetLinkAsync(game.Id, CompanyId + 1)).Data);

        await using (ApplicationDbContext ctx = new(_options))
        {
            (await ctx.GameResults.SingleAsync()).PlayedAtUtc = DateTime.UtcNow.AddMonths(-12).AddDays(-1);
            await ctx.SaveChangesAsync();
        }

        Assert.IsNull((await Service().GetGameAsync(game.ShareToken!)).Data);
    }

    [TestMethod]
    public void AllOn_LeavesPhoneResultsAndPartyPagesOff() =>
        CollectionAssert.AreEqual(new[] { CompanyFeature.PhoneResults, CompanyFeature.PartyPages }, CompanyFeatureCatalog.All.Where(x => !x.InAllOn).Select(x => x.Feature).ToArray());
}
