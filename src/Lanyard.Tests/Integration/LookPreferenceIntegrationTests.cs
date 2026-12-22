using Lanyard.App.Components.Layout;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// The new look is the default. A browser that chose the classic one must get it with none of the new
// look's styles loaded.
[TestClass]
public class LookPreferenceIntegrationTests
{
    private CustomWebApplicationFactory _factory = null!;

    [TestInitialize]
    public void Setup() => _factory = new CustomWebApplicationFactory();

    [TestCleanup]
    public void Cleanup() => _factory.Dispose();

    private async Task<string> GetLoginPageAsync(string? cookieValue)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, "/login");

        if (cookieValue is not null)
        {
            request.Headers.Add("Cookie", $"{UiPreference.CookieName}={cookieValue}");
        }

        HttpResponseMessage response = await _factory.CreateClient().SendAsync(request);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadAsStringAsync();
    }

    [TestMethod]
    public async Task AfterChoosingTheClassicLook_GetsIt()
    {
        string html = await GetLoginPageAsync(UiPreference.ClassicValue);

        StringAssert.Contains(html, "Please select your company");
        Assert.IsFalse(html.Contains("css/lanyard-ui"), "The new look's stylesheet must not load in the classic look.");
        Assert.IsFalse(html.Contains("ly-shell"));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("new")]
    [DataRow("anything-else")]
    public async Task WithoutChoosingTheClassicLook_GetsTheNewOne(string? cookieValue)
    {
        string html = await GetLoginPageAsync(cookieValue);

        StringAssert.Contains(html, "css/lanyard-ui");
        StringAssert.Contains(html, "ly-shell");
        Assert.IsFalse(html.Contains("Please select your company"));
    }

    // Kiosks open these by themselves and never choose a look, so they keep the styles they were built with.
    [TestMethod]
    [DataRow(null, "/", true)]
    [DataRow(null, "/rota/terminal", true)]
    [DataRow(null, "/help/kiosks", true)]
    [DataRow(null, "/kiosk/abc/def", false)]
    [DataRow(null, "/KIOSK/abc/def/", false)]
    [DataRow(null, "/video-publisher/abc", false)]
    [DataRow("new", "/kiosk/abc/def", true)]
    [DataRow("classic", "/", false)]
    [DataRow("classic", "/kiosk/abc/def", false)]
    public void UsesNewLook_FollowsTheCookieAndThePage(string? cookieValue, string path, bool expected)
    {
        Assert.AreEqual(expected, UiPreference.UsesNewLook(cookieValue, path));
    }
}
