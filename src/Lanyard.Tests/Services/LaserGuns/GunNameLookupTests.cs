using Lanyard.Application.Services.LaserGuns;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using static Lanyard.Tests.Services.LaserGuns.GunNameTestData;

namespace Lanyard.Tests.Services.LaserGuns;

/// <summary>
/// Whose names a kiosk's scores get. Everything here reads as the system does, with no company
/// filter, because that is how live scores and shows read them.
/// </summary>
[TestClass]
public class GunNameLookupTests
{
    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [TestMethod]
    public async Task EachKiosk_GetsItsOwnLocationsNames()
    {
        GunNameTestData data = await CreateAsync();
        await using ApplicationDbContext ctx = data.CreateContext();

        GunNameLookup names = await GunNameLookup.LoadAsync(ctx, [data.RiversideKiosk, data.HarbourKiosk, data.OtherCompanyKiosk]);

        Assert.AreEqual("Viper", names.NameOf(data.RiversideKiosk, 4));
        Assert.AreEqual("Cobra", names.NameOf(data.HarbourKiosk, 4));
        Assert.AreEqual("Ghost", names.NameOf(data.OtherCompanyKiosk, 4), "The company's only open venue, as the kiosk has none set");
        Assert.IsNull(names.NameOf(data.RiversideKiosk, 5));
    }

    [TestMethod]
    public async Task AKioskWithNoLocation_GetsNoNames_WhenThereAreSeveralVenues()
    {
        GunNameTestData data = await CreateAsync();
        await using ApplicationDbContext ctx = data.CreateContext();

        Assert.IsNull((await GunNameLookup.LoadAsync(ctx, [data.UnplacedKiosk])).NameOf(data.UnplacedKiosk, 4));
    }

    [TestMethod]
    public async Task ALocationOfAnotherCompany_NeverLendsItsNames()
    {
        GunNameTestData data = await CreateAsync();
        Client misplaced = new() { Id = Guid.NewGuid(), CompanyId = OtherCompanyId, Name = "Misplaced", LocationId = Riverside };
        await data.AddAsync(misplaced);
        await using ApplicationDbContext ctx = data.CreateContext();

        Assert.IsNull((await GunNameLookup.LoadAsync(ctx, [misplaced.Id])).NameOf(misplaced.Id, 4));
    }

    [TestMethod]
    public async Task AClearedName_IsNotUsed()
    {
        GunNameTestData data = await CreateAsync();
        await data.AddAsync(Gun(CompanyId, Riverside, 5, "Hawk", isActive: false));
        await using ApplicationDbContext ctx = data.CreateContext();

        Assert.IsNull((await GunNameLookup.LoadAsync(ctx, [data.RiversideKiosk])).NameOf(data.RiversideKiosk, 5));
    }

    [TestMethod]
    public async Task LiveNames_AreKept_UntilClearedOrAShortWhilePasses()
    {
        GunNameTestData data = await CreateAsync();
        ManualTime time = new();
        LiveGunNames live = data.Live(time);
        async Task<string?> NameAsync() => (await live.ForKioskAsync(data.RiversideKiosk)).NameOf(data.RiversideKiosk, 4);

        Assert.AreEqual("Viper", await NameAsync());

        await data.RenameAsync(Riverside, 4, "Hawk");
        Assert.AreEqual("Viper", await NameAsync());

        live.Clear();
        Assert.AreEqual("Hawk", await NameAsync());

        await data.RenameAsync(Riverside, 4, "Eagle");
        time.Now += TimeSpan.FromSeconds(15);
        Assert.AreEqual("Eagle", await NameAsync());
    }

    [TestMethod]
    public async Task LiveNames_WithTheDatabaseDown_KeepTheLastOnes_AndSoonTryAgain()
    {
        GunNameTestData data = await CreateAsync();
        ManualTime time = new();
        Mock<ISystemDbContextFactory> factory = data.SystemFactory();
        LiveGunNames live = new(factory.Object, time, NullLogger<LiveGunNames>.Instance);
        await live.ForKioskAsync(data.RiversideKiosk);

        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("down"));
        live.Clear();

        Assert.AreEqual("Viper", (await live.ForKioskAsync(data.RiversideKiosk)).NameOf(data.RiversideKiosk, 4));
        Assert.IsNull((await live.ForKioskAsync(data.HarbourKiosk)).NameOf(data.HarbourKiosk, 4));

        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(data.CreateContext);
        time.Now += TimeSpan.FromSeconds(5);

        Assert.AreEqual("Cobra", (await live.ForKioskAsync(data.HarbourKiosk)).NameOf(data.HarbourKiosk, 4));
    }
}
