using Lanyard.App.Components.Layout;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// The new look is opt-in per browser. Everyone else must get the classic one with none of the new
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
    [DataRow(null)]
    [DataRow("anything-else")]
    public async Task WithoutChoosingTheNewLook_GetsTheClassicOne(string? cookieValue)
    {
        string html = await GetLoginPageAsync(cookieValue);

        StringAssert.Contains(html, "Please select your company");
        Assert.IsFalse(html.Contains("css/lanyard-ui"), "The new look's stylesheet must not load in the classic look.");
        Assert.IsFalse(html.Contains("ly-shell"));
    }

    [TestMethod]
    public async Task AfterChoosingTheNewLook_GetsIt()
    {
        string html = await GetLoginPageAsync(UiPreference.NewValue);

        StringAssert.Contains(html, "css/lanyard-ui");
        StringAssert.Contains(html, "ly-shell");
        Assert.IsFalse(html.Contains("Please select your company"));
    }
}
