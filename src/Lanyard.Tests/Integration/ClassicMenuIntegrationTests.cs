using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Lanyard.App.Components.Layout;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// Which link the classic look's menu shows as the page you're on.
[TestClass]
public partial class ClassicMenuIntegrationTests
{
    [GeneratedRegex("<a[^>]*fluent-navitem[^>]*>")]
    private static partial Regex MenuLink();

    [GeneratedRegex("href=\"([^\"]*)\"")]
    private static partial Regex Address();

    // Each section of My shifts has an address of its own, and only Time off has a link of its own.
    [TestMethod]
    [DataRow("/rota", "/rota")]
    [DataRow("/rota/open", "/rota")]
    [DataRow("/rota/hours", "/rota")]
    [DataRow("/rota/availability", "/rota")]
    [DataRow("/rota/time-off", "/rota/time-off")]
    public async Task MyShifts_IsCurrentOnItsSections(string page, string expected)
    {
        using CustomWebApplicationFactory factory = new();
        HttpClient client = factory.CreateClient();
        HttpResponseMessage login = await client.PostAsJsonAsync("/api/auth/login", new LoginDto
        {
            Username = "admin",
            Password = CustomWebApplicationFactory.SeedAdminPassword,
            LocationId = ApplicationDbContext.SeedIpswichLocationId
        });
        login.EnsureSuccessStatusCode();

        // The new look is the default, and the client keeps the sign-in cookie itself.
        using HttpRequestMessage request = new(HttpMethod.Get, page);
        request.Headers.Add("Cookie", $"{UiPreference.CookieName}={UiPreference.ClassicValue}");
        string html = await (await client.SendAsync(request)).Content.ReadAsStringAsync();

        List<string> links = [.. MenuLink().Matches(html).Select(x => x.Value)];
        Assert.IsTrue(links.Count > 20, "The classic menu wasn't found.");
        CollectionAssert.AreEqual(new[] { expected },
            links.Where(x => Regex.IsMatch(x, "class=\"[^\"]*\\bactive\\b")).Select(x => Address().Match(x).Groups[1].Value).Distinct().ToArray());
    }
}
