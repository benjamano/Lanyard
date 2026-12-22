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

    private static int Count(string html, string text) => html.Split(text).Length - 1;

    // Blazor finds the reconnect dialog and the error bar by their ids, and ReconnectModal.razor.js
    // stops dead if a button it wires up is missing. So each look has exactly one of each: the two
    // strips in the new look, the box and the bar in the classic one.
    [TestMethod]
    public async Task NewLook_SaysItIsCutOffWithAStripAlongTheTop()
    {
        string html = await GetLoginPageAsync(UiPreference.NewValue);

        Assert.AreEqual(1, Count(html, "id=\"components-reconnect-modal\""));
        StringAssert.Contains(html, "<dialog id=\"components-reconnect-modal\" class=\"ly-reconnect\"");
        StringAssert.Contains(html, "Reconnecting…");

        foreach (string button in new[] { "components-reconnect-button", "components-resume-button", "components-reload-button" })
        {
            Assert.AreEqual(1, Count(html, $"id=\"{button}\""), $"{button} is wired up by ReconnectModal.razor.js.");
        }

        Assert.AreEqual(1, Count(html, "id=\"blazor-error-ui\""));
        StringAssert.Contains(html, "ly-error-strip");
        StringAssert.Contains(html, "Something went wrong");
    }

    [TestMethod]
    public async Task ClassicLook_KeepsItsReconnectBoxAndErrorBar()
    {
        string html = await GetLoginPageAsync(null);

        Assert.AreEqual(1, Count(html, "id=\"components-reconnect-modal\""));
        Assert.IsFalse(html.Contains("ly-reconnect"), "The strip belongs to the new look.");
        StringAssert.Contains(html, "Connection lost. Reconnecting...");
        Assert.AreEqual(1, Count(html, "id=\"components-reconnect-button\""));
        Assert.AreEqual(1, Count(html, "id=\"components-resume-button\""));

        Assert.AreEqual(1, Count(html, "id=\"blazor-error-ui\""));
        StringAssert.Contains(html, "An unhandled error has occurred.");
        Assert.IsFalse(html.Contains("ly-error-strip"));
    }
}
