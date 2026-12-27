using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// What a kiosk page's first HTML holds before anybody has signed in. The browser has all of it, so
// the show mustn't be there at all, not just be covered up.
[TestClass]
public class KioskSignInPageIntegrationTests
{
    private CustomWebApplicationFactory _factory = null!;

    [TestInitialize]
    public void Setup() => _factory = new CustomWebApplicationFactory();

    [TestCleanup]
    public void Cleanup() => _factory.Dispose();

    private async Task<string> OpenAsync(bool enabled, KioskSignInMode mode)
    {
        Guid kiosk = Guid.NewGuid();
        await KioskTestSupport.RegisterKioskAsync(_factory, kiosk, name: "Arena PC");
        Guid show = Guid.NewGuid();

        await using (ApplicationDbContext ctx = await _factory.Services.GetRequiredService<ISystemDbContextFactory>().CreateDbContextAsync())
        {
            Client client = ctx.Clients.Single(x => x.Id == kiosk);
            client.SignInEnabled = enabled;
            client.LocationId = ApplicationDbContext.SeedIpswichLocationId;
            ctx.ProjectionPrograms.Add(new ProjectionProgram { Id = show, CompanyId = client.CompanyId, Name = "Laser desk", IsActive = true });
            ctx.ClientProjectionSettings.Add(new ClientProjectionSettings { ClientId = kiosk, ProjectionProgramId = show, DisplayIndex = 0, Width = 1920, Height = 1080, IsActive = true, SignInMode = mode });
            await ctx.SaveChangesAsync();
        }

        HttpResponseMessage response = await _factory.CreateClient().GetAsync($"/kiosk/{kiosk}/{show}?display=0&token=copied");
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadAsStringAsync();
    }

    [TestMethod]
    // Choosing widgets isn't built yet, so it hides everything too.
    [DataRow(KioskSignInMode.HideEverything)]
    [DataRow(KioskSignInMode.ChosenWidgets)]
    public async Task SignedOut_TheShowIsntInThePage(KioskSignInMode mode)
    {
        string html = await OpenAsync(enabled: true, mode);

        StringAssert.Contains(html, "Arena PC, ");
        StringAssert.Contains(html, "ks-rest");
        Assert.IsFalse(html.Contains("class=\"show-player\"") || html.Contains("kiosk-show"));
        Assert.IsFalse(html.Contains("ks-names"));
    }

    [TestMethod]
    [DataRow(false, KioskSignInMode.HideEverything)]
    [DataRow(true, KioskSignInMode.Off)]
    public async Task WithoutSignIn_ThePageHasNoneOfIt(bool enabled, KioskSignInMode mode)
    {
        string html = await OpenAsync(enabled, mode);

        StringAssert.Contains(html, "class=\"show-player\"");
        Assert.IsFalse(html.Contains("class=\"ks") || html.Contains("kiosk-sign-in.css"));
    }
}
