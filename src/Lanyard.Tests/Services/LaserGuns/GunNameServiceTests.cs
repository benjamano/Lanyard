using Lanyard.Application.Services.LaserGuns;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static Lanyard.Tests.Services.LaserGuns.GunNameTestData;

namespace Lanyard.Tests.Services.LaserGuns;

[TestClass]
public class GunNameServiceTests
{
    private static async Task<GunNameSheet> SheetAsync(GunNameTestData data, Guid kioskId) => (await data.Service().GetForKioskAsync(kioskId)).Data!;

    private static async Task<Result<bool>> SaveAsync(GunNameTestData data, Func<GunNameSheet, GunNameSheet> change)
    {
        GunNameSheet saved = await SheetAsync(data, data.RiversideKiosk);
        return await data.Service().SaveAsync(data.RiversideKiosk, saved, change(saved));
    }

    private static string List(GunNameSheet sheet) => string.Join(", ", sheet.Guns.Select(x => $"{x.Number}:{x.Name}"));

    [TestMethod]
    public async Task Get_ListsNamedGuns_AndOnesThatPlayedAtThisLocationLately()
    {
        GunNameTestData data = await CreateAsync();
        DateTime now = DateTime.UtcNow;
        await data.AddAsync(
            Game(CompanyId, data.RiversideKiosk, now.AddDays(-1), new GameResultPlayerScore { GunId = 2 }, new GameResultPlayerScore { GunId = 4 }, new GameResultPlayerScore { GunId = 0 }),
            Game(CompanyId, data.RiversideKiosk, now.AddDays(-200), new GameResultPlayerScore { GunId = 9 }),
            Game(CompanyId, data.HarbourKiosk, now.AddDays(-1), new GameResultPlayerScore { GunId = 7 }),
            Game(OtherCompanyId, data.OtherCompanyKiosk, now.AddDays(-1), new GameResultPlayerScore { GunId = 8 }));

        GunNameSheet sheet = await SheetAsync(data, data.RiversideKiosk);

        Assert.AreEqual("Riverside", sheet.LocationName);
        Assert.AreEqual("2:, 4:Viper", List(sheet));
        Assert.AreEqual("4:Ghost, 8:", List(await SheetAsync(data, data.OtherCompanyKiosk)), "Its only venue");
    }

    [TestMethod]
    public async Task Get_AKioskWithNoLocation_HasNowhereToKeepNames()
    {
        GunNameTestData data = await CreateAsync();

        Assert.IsNull((await SheetAsync(data, data.UnplacedKiosk)).LocationId);
    }

    [TestMethod]
    public async Task Save_TrimsNames_AndChangesOnlyThisLocation()
    {
        GunNameTestData data = await CreateAsync();

        Result<bool> result = await SaveAsync(data, x => x with { Guns = [new(4, "  Hawk "), new(5, " Eagle"), new(6, "   ")] });

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.AreEqual("4:Hawk, 5:Eagle", List(await SheetAsync(data, data.RiversideKiosk)));
        Assert.AreEqual("4:Cobra", List(await SheetAsync(data, data.HarbourKiosk)));
        Assert.AreEqual("4:Ghost", List(await SheetAsync(data, data.OtherCompanyKiosk)));
    }

    [TestMethod]
    public async Task Save_ClearingAName_KeepsItsRow_AndNamingItAgainReusesIt()
    {
        GunNameTestData data = await CreateAsync();

        await SaveAsync(data, x => x.With(4, ""));
        Assert.AreEqual("", List(await SheetAsync(data, data.RiversideKiosk)));

        await SaveAsync(data, x => x.With(4, "Hawk"));
        Assert.AreEqual("4:Hawk", List(await SheetAsync(data, data.RiversideKiosk)));

        await using ApplicationDbContext ctx = data.CreateContext();
        Assert.AreEqual(1, await ctx.LaserGuns.CountAsync(x => x.LocationId == Riverside && x.GunNumber == 4));
    }

    [TestMethod]
    public async Task Save_TwoGunsSwappingNames_IsFine()
    {
        GunNameTestData data = await CreateAsync();
        await data.AddAsync(Gun(CompanyId, Riverside, 5, "Hawk"));

        Result<bool> result = await SaveAsync(data, x => x.With(4, "Hawk").With(5, "Viper"));

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.AreEqual("4:Hawk, 5:Viper", List(await SheetAsync(data, data.RiversideKiosk)));
    }

    [TestMethod]
    public async Task Save_RefusesANameSomeoneElseGaveAnotherGunMeanwhile()
    {
        GunNameTestData data = await CreateAsync();
        GunNameSheet opened = await SheetAsync(data, data.RiversideKiosk);
        await data.AddAsync(Gun(CompanyId, Riverside, 9, "Hawk"));

        Result<bool> result = await data.Service().SaveAsync(data.RiversideKiosk, opened, opened.With(5, "hawk"));

        Assert.AreEqual("gun 5: same name as gun 9", result.Error);
        Assert.AreEqual("4:Viper, 9:Hawk", List(await SheetAsync(data, data.RiversideKiosk)));
    }

    [TestMethod]
    [DataRow(4, "Thirteen char", DisplayName = "Too long")]
    [DataRow(0, "Hawk", DisplayName = "No such number")]
    [DataRow(1000, "Hawk", DisplayName = "Number too high")]
    public async Task Save_RefusesWhatTheScoreboardCantShow(int number, string name)
    {
        GunNameTestData data = await CreateAsync();

        Assert.IsFalse((await SaveAsync(data, x => x.With(number, name))).IsSuccess);
        Assert.AreEqual("4:Viper", List(await SheetAsync(data, data.RiversideKiosk)));
    }

    [TestMethod]
    public async Task Save_RefusesAnotherCompanysLocation()
    {
        GunNameTestData data = await CreateAsync();
        GunNameSheet theirs = await SheetAsync(data, data.OtherCompanyKiosk);

        Assert.IsFalse((await data.Service().SaveAsync(data.RiversideKiosk, theirs, theirs.With(4, "Mine"))).IsSuccess);
        Assert.AreEqual("4:Ghost", List(await SheetAsync(data, data.OtherCompanyKiosk)));
    }

    [TestMethod]
    public async Task Save_RefusesTheOldLocationsNames_OnceTheKioskHasMoved()
    {
        GunNameTestData data = await CreateAsync();
        GunNameSheet opened = await SheetAsync(data, data.RiversideKiosk);

        await using (ApplicationDbContext ctx = data.CreateContext())
        {
            (await ctx.Clients.FirstAsync(x => x.Id == data.RiversideKiosk)).LocationId = Harbour;
            await ctx.SaveChangesAsync();
        }

        Assert.IsFalse((await data.Service().SaveAsync(data.RiversideKiosk, opened, opened.With(4, "Hawk"))).IsSuccess);

        await using ApplicationDbContext after = data.CreateContext();
        Assert.IsFalse(await after.LaserGuns.AnyAsync(x => x.Name == "Hawk"));
    }

    [TestMethod]
    public async Task Save_ShowsOnTheNextLiveScore()
    {
        GunNameTestData data = await CreateAsync();
        LiveGunNames live = data.Live();
        await live.ForKioskAsync(data.RiversideKiosk);
        GunNameSheet saved = await SheetAsync(data, data.RiversideKiosk);

        await data.Service(live).SaveAsync(data.RiversideKiosk, saved, saved.With(4, "Hawk"));

        Assert.AreEqual("Hawk", (await live.ForKioskAsync(data.RiversideKiosk)).NameOf(data.RiversideKiosk, 4));
    }
}
