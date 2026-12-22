using System.Text.RegularExpressions;
using System.Net;
using System.Net.Http.Json;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// "/" is the staff dashboard (Home.razor, [Authorize]) for signed-in users and the public
// homepage for everyone else - RouteAuthorizationGate swaps one for the other.
[TestClass]
public class PublicHomepageIntegrationTests
{
    private CustomWebApplicationFactory _factory = null!;

    [TestInitialize]
    public void Setup()
    {
        _factory = new CustomWebApplicationFactory();
    }

    [TestCleanup]
    public void Cleanup()
    {
        _factory.Dispose();
    }

    private static HttpClient NoRedirects(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    [TestMethod]
    public async Task AnonymousVisitor_GetsThePublicHomepage_NotALoginRedirect()
    {
        HttpResponseMessage response = await NoRedirects(_factory).GetAsync("/");
        string html = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        StringAssert.Contains(html, "Run your whole venue from one app.");
        StringAssert.Contains(html, "href=\"/login\"");
    }

    [TestMethod]
    public async Task DemoSection_IsHiddenUnlessTheDemoIsEnabled()
    {
        string html = await NoRedirects(_factory).GetStringAsync("/");

        Assert.IsFalse(html.Contains("/api/auth/demo-login"), "No demo buttons should show while Demo:Enabled is off.");

        using WebApplicationFactory<Program> demoFactory = _factory.WithWebHostBuilder(b => b.UseSetting("Demo:Enabled", "true"));
        string demoHtml = await NoRedirects(demoFactory).GetStringAsync("/");

        StringAssert.Contains(demoHtml, "/api/auth/demo-login?role=admin");
        StringAssert.Contains(demoHtml, "/api/auth/demo-login?role=manager");
        StringAssert.Contains(demoHtml, "/api/auth/demo-login?role=staff");
    }

    [TestMethod]
    public async Task SignedInUser_StillGetsTheStaffHome()
    {
        HttpClient client = _factory.CreateClient();

        HttpResponseMessage login = await client.PostAsJsonAsync("/api/auth/login", new LoginDto
        {
            Username = "admin",
            Password = CustomWebApplicationFactory.SeedAdminPassword,
            LocationId = ApplicationDbContext.SeedIpswichLocationId
        });
        Assert.IsTrue(login.IsSuccessStatusCode);

        string html = await client.GetStringAsync("/");

        Assert.IsFalse(html.Contains("Run your whole venue from one app."));
        StringAssert.Contains(html, "<title>Staff Home</title>");
    }

    private const string PublicHost = "https://lanyard.benjaminmercer.co.uk";

    private HttpClient OnHost(string baseAddress) =>
        _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri(baseAddress) });

    // The homepage is the one page search engines may index - and only on the public host.
    [TestMethod]
    public async Task Homepage_OnThePublicHost_IsIndexableWithItsOwnTitleAndDescription()
    {
        HttpResponseMessage response = await OnHost(PublicHost).GetAsync("/");
        string html = await response.Content.ReadAsStringAsync();

        Assert.IsFalse(response.Headers.Contains("X-Robots-Tag"), "The public homepage must not be marked noindex.");
        Assert.AreEqual(1, Regex.Matches(html, "<title>").Count, "Exactly one <title>, or crawlers may pick the generic one.");
        StringAssert.Contains(html, "<title>Lanyard - run your whole venue from one app</title>");
        Assert.AreEqual(1, Regex.Matches(html, "<meta name=\"description\"").Count);
        StringAssert.Contains(html, "<link rel=\"canonical\" href=\"https://lanyard.benjaminmercer.co.uk/\"");
        StringAssert.Contains(html, "<meta property=\"og:image\" content=\"https://lanyard.benjaminmercer.co.uk/logo.png\"");
    }

    [TestMethod]
    public async Task EverythingElse_StaysOutOfSearchResults()
    {
        // Another host (staging, Railway's own address) and any other page on the public host.
        HttpResponseMessage otherHost = await OnHost("https://staging.example.com").GetAsync("/");
        HttpResponseMessage login = await OnHost(PublicHost).GetAsync("/login");

        Assert.AreEqual("noindex, nofollow", otherHost.Headers.GetValues("X-Robots-Tag").Single());
        Assert.AreEqual("noindex, nofollow", login.Headers.GetValues("X-Robots-Tag").Single());
    }

    [TestMethod]
    public async Task RobotsTxt_AllowsOnlyTheHomepage()
    {
        string robots = await OnHost(PublicHost).GetStringAsync("/robots.txt");

        StringAssert.Contains(robots, "Allow: /$");
        StringAssert.Contains(robots, "Disallow: /");
        StringAssert.Contains(robots, "Sitemap: https://lanyard.benjaminmercer.co.uk/sitemap.xml");
        StringAssert.Contains(await OnHost(PublicHost).GetStringAsync("/sitemap.xml"), "<loc>https://lanyard.benjaminmercer.co.uk/</loc>");
    }

    [TestMethod]
    public async Task Homepage_HasAContactSectionWithTheConfiguredAddress()
    {
        string html = await NoRedirects(_factory).GetStringAsync("/");

        StringAssert.Contains(html, "Get in touch");
        StringAssert.Contains(html, "href=\"mailto:benmercer76@btinternet.com?subject=Lanyard%20enquiry\"");
        StringAssert.Contains(html, "href=\"#contact\"");
    }

    // The preview look (the lanyard.look cookie) has its own homepage; the tests above are the classic one.
    private static async Task<string> GetNewLookHomepageAsync(WebApplicationFactory<Program> factory, string baseAddress = "http://localhost")
    {
        HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri(baseAddress) });
        using HttpRequestMessage request = new(HttpMethod.Get, "/");
        request.Headers.Add("Cookie", $"{Lanyard.App.Components.Layout.UiPreference.CookieName}={Lanyard.App.Components.Layout.UiPreference.NewValue}");

        HttpResponseMessage response = await client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        return await response.Content.ReadAsStringAsync();
    }

    [TestMethod]
    public async Task NewLook_AnonymousVisitor_GetsItsOwnHomepage_WithTheSameTitleAndTags()
    {
        string html = await GetNewLookHomepageAsync(_factory, PublicHost);

        StringAssert.Contains(html, "class=\"npl\"");
        Assert.IsFalse(html.Contains("landing-hero"), "The classic page must not be rendered as well.");
        StringAssert.Contains(html, "Run your whole venue from one app.");
        StringAssert.Contains(html, "href=\"/login\"");
        StringAssert.Contains(html, "Sign in");
        Assert.AreEqual(1, Regex.Matches(html, "<title>").Count);
        StringAssert.Contains(html, "<title>Lanyard - run your whole venue from one app</title>");
        Assert.AreEqual(1, Regex.Matches(html, "<meta name=\"description\"").Count);
        Assert.AreEqual(1, Regex.Matches(html, "\"@type\":\"FAQPage\"").Count);
    }

    [TestMethod]
    public async Task NewLook_DemoBadges_ShowOnlyWhileTheDemoIsEnabled()
    {
        string html = await GetNewLookHomepageAsync(_factory);

        Assert.IsFalse(html.Contains("/api/auth/demo-login"), "No badges should show while Demo:Enabled is off.");
        Assert.IsFalse(html.Contains("Pick up a badge"));
        StringAssert.Contains(html, "/images/landing/new/chat-light.webp");

        using WebApplicationFactory<Program> demoFactory = _factory.WithWebHostBuilder(b => b.UseSetting("Demo:Enabled", "true"));
        string demoHtml = await GetNewLookHomepageAsync(demoFactory);

        // A real link on each badge, so the demo opens even before the page is interactive.
        StringAssert.Contains(demoHtml, "href=\"/api/auth/demo-login?role=admin\"");
        StringAssert.Contains(demoHtml, "href=\"/api/auth/demo-login?role=manager\"");
        StringAssert.Contains(demoHtml, "href=\"/api/auth/demo-login?role=staff\"");
        StringAssert.Contains(demoHtml, "Alex Morgan");
        StringAssert.Contains(demoHtml, "Priya Patel");
        StringAssert.Contains(demoHtml, "Jordan Lee");
    }

    [TestMethod]
    public async Task NewLook_EveryPictureOnThePage_Exists()
    {
        using WebApplicationFactory<Program> demoFactory = _factory.WithWebHostBuilder(b => b.UseSetting("Demo:Enabled", "true"));
        string html = await GetNewLookHomepageAsync(demoFactory);
        HttpClient client = demoFactory.CreateClient();

        List<string> pictures = Regex.Matches(html, "src=\"(/images/landing/new/[^\"]+)\"").Select(m => m.Groups[1].Value).Distinct().ToList();

        // Six tabs, one of them three phones, each in light and in dark.
        Assert.AreEqual(16, pictures.Count);

        foreach (string picture in pictures)
        {
            HttpResponseMessage response = await client.GetAsync(picture);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, picture);
        }
    }

    [TestMethod]
    public async Task NewLook_ContactSection_FollowsTheConfiguredAddress()
    {
        string html = await GetNewLookHomepageAsync(_factory);

        StringAssert.Contains(html, "href=\"mailto:benmercer76@btinternet.com?subject=Lanyard%20enquiry\"");
        StringAssert.Contains(html, "id=\"contact\"");

        using WebApplicationFactory<Program> noContact = _factory.WithWebHostBuilder(b => b.UseSetting("PublicSite:ContactEmail", ""));
        string without = await GetNewLookHomepageAsync(noContact);

        Assert.IsFalse(without.Contains("mailto:"), "No address configured, so no contact section.");
        Assert.IsFalse(without.Contains("href=\"#contact\""), "Nothing may link to a section that isn't there.");
        StringAssert.Contains(without, "How to get started");
    }

    [TestMethod]
    public async Task ContactSection_IsLeftOutWithoutAnAddress()
    {
        using WebApplicationFactory<Program> noContact = _factory.WithWebHostBuilder(b => b.UseSetting("PublicSite:ContactEmail", ""));

        string html = await NoRedirects(noContact).GetStringAsync("/");

        Assert.IsFalse(html.Contains("mailto:"), "No address configured, so no contact section.");
    }
}
