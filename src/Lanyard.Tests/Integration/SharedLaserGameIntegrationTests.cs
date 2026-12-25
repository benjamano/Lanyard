using System.Net;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Enum;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// The page is served with nobody signed in, so the route, status, headers and what's left out of it
// are checked through the real pipeline.
[TestClass]
public class SharedLaserGameIntegrationTests
{
    private const string Token = "AAAAAAAAAAAAAAAAAAAAAA";

    private CustomWebApplicationFactory _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Setup()
    {
        _factory = new CustomWebApplicationFactory();
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    [TestCleanup]
    public void Cleanup() => _factory.Dispose();

    private async Task SeedGameAsync()
    {
        await using ApplicationDbContext ctx = await _factory.Services.GetRequiredService<ISystemDbContextFactory>().CreateDbContextAsync();
        Location location = await ctx.Locations.SingleAsync(x => x.Id == ApplicationDbContext.SeedIpswichLocationId);
        Client kiosk = new() { Id = Guid.NewGuid(), Name = "Arena", CompanyId = location.CompanyId, LocationId = location.Id };

        Assert.IsFalse(await ctx.LocationFeatureSettings.AnyAsync(x => x.Feature == CompanyFeature.PhoneResults), "A new database starts with phone results off.");

        ctx.Clients.Add(kiosk);
        ctx.LocationFeatureSettings.Add(new LocationFeatureSetting { LocationId = location.Id, Feature = CompanyFeature.PhoneResults, IsEnabled = true });
        ctx.GameResults.Add(new GameResult
        {
            Id = Guid.NewGuid(),
            CompanyId = location.CompanyId,
            ClientId = kiosk.Id,
            PlayedAtUtc = DateTime.UtcNow,
            ShareToken = Token,
            ShareLocationId = location.Id,
            PlayerScores =
            [
                new() { Id = Guid.NewGuid(), GunId = 4, Score = 1200, Accuracy = 31, Team = Team.Red },
                new() { Id = Guid.NewGuid(), GunId = 9, Score = 800, Accuracy = 22, Team = Team.Green }
            ]
        });
        await ctx.SaveChangesAsync();
    }

    [TestMethod]
    public async Task AGame_OpensSignedOut_WithNoScriptsOrCookies()
    {
        await SeedGameAsync();

        HttpResponseMessage response = await _client.GetAsync($"/g/{Token}");
        string html = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Which gun did you have?", html);
        Assert.DoesNotContain("<script", html);
        Assert.IsFalse(response.Headers.Contains("Set-Cookie"));
        Assert.AreEqual("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        Assert.Contains("noindex", response.Headers.GetValues("X-Robots-Tag").Single());

        string result = await _client.GetStringAsync($"/g/{Token}?gun=9");
        Assert.Contains("2nd", result);
        Assert.Contains("Red won", result);
        Assert.Contains("Which gun did you have?", await _client.GetStringAsync($"/g/{Token}?gun=nonsense"));
    }

    [TestMethod]
    public async Task AnUnknownLink_SaysItHasEnded()
    {
        HttpResponseMessage response = await _client.GetAsync("/g/BBBBBBBBBBBBBBBBBBBBBB");

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("This link has ended", await response.Content.ReadAsStringAsync());
    }

    // The limit is per address, and everyone at the venue shares one.
    [TestMethod]
    public async Task AWholeVenueScanningAtOnce_IsNotTurnedAway()
    {
        await SeedGameAsync();

        for (int i = 0; i < 80; i++)
        {
            Assert.AreEqual(HttpStatusCode.OK, (await _client.GetAsync($"/g/{Token}?gun=4")).StatusCode);
        }
    }
}
