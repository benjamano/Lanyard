using System.Net;
using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// Both pages are served with nobody signed in, so the route, status, headers and what's left out of
// them are checked through the real pipeline.
[TestClass]
public class PartyPageIntegrationTests
{
    private const string Parent = "AAAAAAAAAAAAAAAAAAAAAA";
    private const string Invite = "CCCCCCCCCCCCCCCCCCCCCC";

    private CustomWebApplicationFactory _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public async Task SetupAsync()
    {
        _factory = new CustomWebApplicationFactory();
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        await using ApplicationDbContext ctx = await ContextAsync();
        Location location = await ctx.Locations.SingleAsync(x => x.Id == ApplicationDbContext.SeedIpswichLocationId);
        Assert.IsFalse(await ctx.LocationFeatureSettings.AnyAsync(x => x.Feature == CompanyFeature.PartyPages), "A new database starts with party pages off.");

        DateTime start = RotaTime.StartOfDayUtc(RotaTime.Today(DateTime.UtcNow).AddDays(20)).AddHours(12);
        PartyBooking party = new()
        {
            Id = Guid.NewGuid(), CompanyId = location.CompanyId, LocationId = location.Id, StartUtc = start, EndUtc = start.AddHours(2),
            ChildName = "Noah Surname", ChildAgeTurning = 6, ContactName = "Megan Parent", ContactPhone = "07700 900871", ExpectedChildren = 12, ExpectedAdults = 9,
            AllergyNotes = "Sesame", Notes = "Private note", TotalPrice = 987
        };
        ctx.PartyBookings.Add(party);
        ctx.PartyParentLinks.Add(new PartyParentLink { Id = Guid.NewGuid(), CompanyId = location.CompanyId, PartyBookingId = party.Id, ParentToken = Parent, InviteToken = Invite });
        ctx.LocationFeatureSettings.Add(new LocationFeatureSetting { LocationId = location.Id, Feature = CompanyFeature.PartyPages, IsEnabled = true });
        await ctx.SaveChangesAsync();
    }

    [TestCleanup]
    public void Cleanup() => _factory.Dispose();

    private Task<ApplicationDbContext> ContextAsync() => _factory.Services.GetRequiredService<ISystemDbContextFactory>().CreateDbContextAsync();

    private static void AssertPrivate(HttpResponseMessage response)
    {
        Assert.IsFalse(response.Headers.Contains("Set-Cookie"));
        Assert.AreEqual("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        Assert.IsTrue(response.Headers.CacheControl?.NoStore == true);
        Assert.Contains("noindex", response.Headers.GetValues("X-Robots-Tag").Single());
    }

    private Task<HttpResponseMessage> PostAsync(string token, params (string Key, string Value)[] fields) =>
        _client.PostAsync($"/p/{token}", new FormUrlEncodedContent(fields.Select(x => KeyValuePair.Create(x.Key, x.Value))));

    [TestMethod]
    public async Task TheParent_AnswersSignedOut_AndTheirAllergiesNeverComeBack()
    {
        HttpResponseMessage first = await _client.GetAsync($"/p/{Parent}");
        AssertPrivate(first);
        string html = await first.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);

        foreach (string hidden in new[] { "Surname", "Megan", "Sesame", "Private note", "987", "07700", "<title>Noah" })
        {
            Assert.DoesNotContain(hidden, html);
        }

        // Without the tick nothing is saved, and what was typed comes back to be fixed.
        HttpResponseMessage unticked = await PostAsync(Parent, ("children", "14"), ("adults", "9"), ("allergies", "yes"), ("details", "Egg & dairy"));
        AssertPrivate(unticked);
        string again = WebUtility.HtmlDecode(await unticked.Content.ReadAsStringAsync());
        Assert.Contains("Tick the box", again);
        Assert.Contains("Egg & dairy", again);

        HttpResponseMessage saved = await PostAsync(Parent, ("children", "14"), ("adults", "9"), ("allergies", "yes"), ("details", "Egg & dairy"), ("agree", "yes"));
        Assert.AreEqual(HttpStatusCode.SeeOther, saved.StatusCode);
        Assert.AreEqual($"/p/{Parent}", saved.Headers.Location?.ToString());

        foreach (string url in new[] { $"/p/{Parent}", $"/p/{Parent}?change=1", $"/i/{Invite}", $"/p/{Parent}/calendar.ics", $"/i/{Invite}/calendar.ics" })
        {
            string page = await _client.GetStringAsync(url);
            Assert.DoesNotContain("dairy", page, url);
            Assert.DoesNotContain("Sesame", page, url);
        }

        await using ApplicationDbContext ctx = await ContextAsync();
        PartyBooking party = await ctx.PartyBookings.SingleAsync(x => x.ChildName == "Noah Surname");
        Assert.AreEqual((14, "Sesame; Egg & dairy"), (party.ExpectedChildren, party.AllergyNotes));
    }

    [TestMethod]
    public async Task TheInvitation_ShowsNoNumbersAndTakesNoAnswers()
    {
        HttpResponseMessage response = await _client.GetAsync($"/i/{Invite}");
        AssertPrivate(response);
        string html = await response.Content.ReadAsStringAsync();

        Assert.Contains("Noah", html);

        foreach (string hidden in new[] { "Surname", "Children", "Allerg", "<form", Parent, "<title>Noah" })
        {
            Assert.DoesNotContain(hidden, html);
        }

        Assert.IsFalse((await _client.PostAsync($"/i/{Invite}", new FormUrlEncodedContent([KeyValuePair.Create("children", "99")]))).IsSuccessStatusCode);
    }

    [TestMethod]
    public async Task AnUnknownLink_SaysThePageHasClosed()
    {
        foreach (string path in new[] { "/p/BBBBBBBBBBBBBBBBBBBBBB", "/i/BBBBBBBBBBBBBBBBBBBBBB", "/p/x", $"/p/{Invite}", $"/i/{Parent}" })
        {
            HttpResponseMessage response = await _client.GetAsync(path);
            string html = await response.Content.ReadAsStringAsync();

            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode, path);
            Assert.Contains("This party page has closed", html);
            Assert.DoesNotContain("Noah", html);
        }
    }

    [TestMethod]
    public async Task AdultsNobodyHasCounted_AreLeftEmpty()
    {
        await using ApplicationDbContext ctx = await ContextAsync();
        (await ctx.PartyBookings.SingleAsync(x => x.ChildName == "Noah Surname")).ExpectedAdults = null;
        await ctx.SaveChangesAsync();

        StringAssert.DoesNotMatch(await _client.GetStringAsync($"/p/{Parent}"), new("name=\"adults\"[^>]* value="));
        string html = await (await PostAsync(Parent, ("children", "14"), ("adults", ""), ("allergies", "no"))).Content.ReadAsStringAsync();
        Assert.Contains("Enter how many adults are coming.", html);
    }

    [TestMethod]
    public async Task NoAnswerByTheDeadline_NeverReadsAsNoAllergies()
    {
        await using ApplicationDbContext ctx = await ContextAsync();
        PartyBooking party = await ctx.PartyBookings.SingleAsync(x => x.ChildName == "Noah Surname");
        (party.StartUtc, party.EndUtc) = (DateTime.UtcNow.AddHours(20), DateTime.UtcNow.AddHours(22));
        await ctx.SaveChangesAsync();

        string html = await _client.GetStringAsync($"/p/{Parent}");
        Assert.Contains("Changes closed on", html);
        Assert.Contains("Not answered", html);
        Assert.DoesNotContain("None given", html);
    }

    [TestMethod]
    public async Task ThePreview_NeedsAManager() =>
        Assert.AreNotEqual(HttpStatusCode.OK, (await _client.GetAsync($"/manage/parties/parent-page-preview?location={ApplicationDbContext.SeedIpswichLocationId}")).StatusCode);
}
