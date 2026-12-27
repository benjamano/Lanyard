using System.Net;
using Lanyard.Application.Services.VideoStreaming;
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

        string token = _factory.Services.GetRequiredService<IVideoStreamTokenService>().IssueViewerToken(kiosk);
        HttpResponseMessage response = await _factory.CreateClient().GetAsync($"/kiosk/{kiosk}/{show}?display=0&token={Uri.EscapeDataString(token)}");
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadAsStringAsync();
    }

    // Its dashboards leave out what isn't for whoever is there: KioskChosenWidgetsTests.
    [TestMethod]
    public async Task ChosenWidgets_TheShowIsThereSignedOut_WithSignInAboveIt()
    {
        string html = await OpenAsync(enabled: true, KioskSignInMode.ChosenWidgets);

        StringAssert.Contains(html, "class=\"ks-bar\"");
        StringAssert.Contains(html, "class=\"show-player\"");
        Assert.IsFalse(html.Contains("data-session"), "The page would count down to signing out.");
        Assert.IsFalse(html.Contains("Sign out") || html.Contains("ks-names"));
    }

    [TestMethod]
    public async Task SignedOut_TheShowIsntInThePage()
    {
        string html = await OpenAsync(enabled: true, KioskSignInMode.HideEverything);

        StringAssert.Contains(html, "Arena PC, ");
        StringAssert.Contains(html, "ks-rest");
        Assert.IsFalse(html.Contains("class=\"show-player\"") || html.Contains("kiosk-show"));
        Assert.IsFalse(html.Contains("ks-names"));
    }

    // Whoever scans the code signs in to Lanyard first, and learns nothing about the kiosk until then.
    [TestMethod]
    public async Task ScannedCode_WhenSignedOut_GoesToSignInAndBack()
    {
        HttpClient phone = _factory.CreateClient(new() { AllowAutoRedirect = false });
        HttpResponseMessage response = await phone.GetAsync("/kiosk-sign-in/abc123");

        Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode);
        StringAssert.Contains(response.Headers.Location!.OriginalString, "/HandleLogin?ReturnUrl=%2Fkiosk-sign-in%2Fabc123");
        Assert.IsFalse(response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? cookies) && cookies.Any(x => x.StartsWith("lanyard-kiosk-qr-hold")), "A code nobody issued was kept.");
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
