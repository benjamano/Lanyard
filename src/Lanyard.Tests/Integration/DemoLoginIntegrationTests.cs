using Lanyard.Infrastructure.DTO;
using System.Net.Http.Json;
using System.Net;
using System.Text.RegularExpressions;
using Lanyard.Application.Services.Demo;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// The homepage's one-click "Explore as ..." buttons, end to end: GET renders a self-submitting form
// with an antiforgery token, the POST signs the visitor in to the demo company.
[TestClass]
public class DemoLoginIntegrationTests
{
    private CustomWebApplicationFactory _baseFactory = null!;
    private WebApplicationFactory<Program> _factory = null!;

    [TestInitialize]
    public async Task Setup()
    {
        _baseFactory = new CustomWebApplicationFactory();
        _factory = _baseFactory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Demo:Enabled", "true");

            // The nightly reset uses ExecuteDelete, which EF InMemory can't run - the demo company is
            // seeded by hand below instead (DemoResetServiceTests covers the reset itself).
            b.ConfigureServices(services =>
            {
                ServiceDescriptor? reset = services.FirstOrDefault(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(DemoResetHostedService));

                if (reset is not null)
                {
                    services.Remove(reset);
                }
            });
        });

        _factory.CreateClient();

        using IServiceScope scope = _factory.Services.CreateScope();
        ApplicationDbContext ctx = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        UserManager<UserProfile> userManager = scope.ServiceProvider.GetRequiredService<UserManager<UserProfile>>();

        Company demo = new() { Name = "Demo Co", IsDemo = true, IsActive = true };
        ctx.Companies.Add(demo);
        await ctx.SaveChangesAsync();

        Location location = new() { CompanyId = demo.Id, Name = "Demo Town", IsActive = true };
        ctx.Locations.Add(location);
        await ctx.SaveChangesAsync();

        UserProfile staff = new() { Id = DemoAccounts.StaffUserId, UserName = DemoAccounts.StaffUserId, FirstName = "Jordan", LastName = "Lee" };
        Assert.IsTrue((await userManager.CreateAsync(staff)).Succeeded);
        await userManager.AddToRoleAsync(staff, "Staff");

        ctx.UserLocationMemberships.Add(new UserLocationMembership { UserId = staff.Id, LocationId = location.Id });
        await ctx.SaveChangesAsync();
    }

    [TestCleanup]
    public void Cleanup()
    {
        _factory.Dispose();
        _baseFactory.Dispose();
    }

    private HttpClient NoRedirects() => _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private static Dictionary<string, string> ReadHiddenFields(string html) =>
        Regex.Matches(html, "<input type=\"hidden\" name=\"([^\"]+)\" value=\"([^\"]*)\"")
            .ToDictionary(m => WebUtility.HtmlDecode(m.Groups[1].Value), m => WebUtility.HtmlDecode(m.Groups[2].Value));

    [TestMethod]
    public async Task ExploreAsStaff_SignsTheVisitorInToTheDemoCompany()
    {
        HttpClient client = NoRedirects();

        string formHtml = await client.GetStringAsync("/api/auth/demo-login?role=staff");
        Dictionary<string, string> fields = ReadHiddenFields(formHtml);

        Assert.AreEqual("staff", fields["role"]);

        HttpResponseMessage login = await client.PostAsync("/api/auth/demo-login", new FormUrlEncodedContent(fields));

        Assert.AreEqual(HttpStatusCode.Redirect, login.StatusCode);
        Assert.AreEqual("/", login.Headers.Location?.OriginalString);

        string home = await client.GetStringAsync("/");

        StringAssert.Contains(home, "<title>Staff home</title>");
        StringAssert.Contains(home, "exploring the Lanyard demo");
    }

    // None of this may wait for the page to go live, or it pops in a second after everything else.
    [TestMethod]
    public async Task FirstHtml_HasTheCompanyAndItsColourAndTheSeason()
    {
        using (IServiceScope scope = _factory.Services.CreateScope())
        {
            ApplicationDbContext ctx = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Company demo = ctx.Companies.Single(x => x.IsDemo);
            demo.ThemeColorHex = "#6D28D9";
            demo.SeasonalThemeSetting = SeasonalThemeSetting.NewYear;
            await ctx.SaveChangesAsync();
        }

        HttpClient client = NoRedirects();
        Assert.IsFalse((await client.GetStringAsync("/")).Contains("data-accent"), "The public homepage keeps Lanyard's own colour.");

        Dictionary<string, string> fields = ReadHiddenFields(await client.GetStringAsync("/api/auth/demo-login?role=staff"));
        await client.PostAsync("/api/auth/demo-login", new FormUrlEncodedContent(fields));
        string home = await client.GetStringAsync("/");

        StringAssert.Contains(home, "data-accent=\"#6D28D9\"");
        StringAssert.Matches(home, new Regex("class=\"ly-brand-name\"[^>]*>Demo Co<"));
        StringAssert.Matches(home, new Regex("class=\"ly-shell\"[^>]*data-season=\"newyear\""));
        StringAssert.Contains(home, "js/seasonStart");
    }

    [TestMethod]
    public async Task DemoLogin_WithoutTheAntiforgeryToken_IsRejected()
    {
        HttpResponseMessage response = await NoRedirects().PostAsync("/api/auth/demo-login",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["role"] = "staff" }));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task DemoLogin_ForAnUnknownRole_IsNotFound()
    {
        HttpResponseMessage response = await NoRedirects().GetAsync("/api/auth/demo-login?role=superuser");

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task DemoLogin_WhenTheDemoIsOff_IsNotFound()
    {
        // The base factory has no Demo:Enabled.
        HttpResponseMessage response = await _baseFactory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false })
            .GetAsync("/api/auth/demo-login?role=staff");

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    // The website lookup makes the server fetch a URL, so only demo sessions may use it.
    [TestMethod]
    public async Task WebsiteLookup_IsNotAvailableOutsideTheDemo()
    {
        HttpClient client = NoRedirects();
        HttpResponseMessage login = await client.PostAsync("/api/auth/login", JsonContent.Create(new LoginDto
        {
            Username = "admin",
            Password = CustomWebApplicationFactory.SeedAdminPassword,
            LocationId = ApplicationDbContext.SeedIpswichLocationId
        }));
        Assert.IsTrue(login.IsSuccessStatusCode);

        HttpResponseMessage lookup = await client.PostAsync("/api/demo/branding/lookup", JsonContent.Create(new { url = "example.com" }));

        Assert.AreEqual(HttpStatusCode.NotFound, lookup.StatusCode);
    }
}
