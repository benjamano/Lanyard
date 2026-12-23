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
        string html = await GetLoginPageAsync(UiPreference.ClassicValue);

        Assert.AreEqual(1, Count(html, "id=\"components-reconnect-modal\""));
        Assert.IsFalse(html.Contains("ly-reconnect"), "The strip belongs to the new look.");
        StringAssert.Contains(html, "Connection lost. Reconnecting...");
        Assert.AreEqual(1, Count(html, "id=\"components-reconnect-button\""));
        Assert.AreEqual(1, Count(html, "id=\"components-resume-button\""));

        Assert.AreEqual(1, Count(html, "id=\"blazor-error-ui\""));
        StringAssert.Contains(html, "An unhandled error has occurred.");
        Assert.IsFalse(html.Contains("ly-error-strip"));
    }

    // The new look's loading placeholders are not status regions (a page that loaded in four parts
    // said "Loading" four times). The page has the one region instead, empty until loadingVoice.js
    // puts the word in it, and the script that does.
    [TestMethod]
    public async Task NewLook_HasOneRegionThatSaysLoadingForThePage()
    {
        string html = await GetLoginPageAsync(UiPreference.NewValue);

        Assert.AreEqual(1, Count(html, "id=\"ly-loading-voice\""));
        Assert.IsTrue(LoadingRegion().IsMatch(html), "A status region, with nothing in it yet.");
        Assert.HasCount(1, LoadingVoiceScript().Matches(html));
    }

    // The classic look keeps its own "Loading..." text, and loads none of this.
    [TestMethod]
    public async Task ClassicLook_HasNoLoadingRegionOrItsScript()
    {
        string html = await GetLoginPageAsync(UiPreference.ClassicValue);

        Assert.IsFalse(html.Contains("ly-loading-voice"));
        Assert.HasCount(0, LoadingVoiceScript().Matches(html));
    }

    // The page's elements carry its scoped-style attribute, and the import map lists every script
    // by name in both looks, so neither is looked for as plain text.
    private static System.Text.RegularExpressions.Regex LoadingRegion() =>
        new("<div id=\"ly-loading-voice\" class=\"ly-sr-only\" role=\"status\"[^>]*></div>");

    private static System.Text.RegularExpressions.Regex LoadingVoiceScript() =>
        new("<script[^>]*\\ssrc=\"[^\"]*js/loadingVoice[^\"]*\"[^>]*\\sdefer");

    [TestMethod]
    [DataRow("/kiosk/00000000-0000-0000-0000-000000000001/00000000-0000-0000-0000-000000000002")]
    [DataRow("/video-publisher/00000000-0000-0000-0000-000000000001")]
    public async Task KioskOutput_WithNothingChosen_StaysClassic(string path)
    {
        HttpClient client = _factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        HttpResponseMessage response = await client.GetAsync(path);
        string html = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(System.Net.HttpStatusCode.OK, response.StatusCode, "The page itself must answer, not a redirect to another page.");
        StringAssert.Contains(html, "<html");
        Assert.IsFalse(html.Contains("css/lanyard-ui"), "The new look's stylesheet must not load on kiosk output.");
        Assert.IsFalse(System.Text.RegularExpressions.Regex.IsMatch(html, "<html[^>]*data-look"), "The page must not be marked as the new look.");
    }

    [TestMethod]
    public async Task ChoosingTheClassicLook_IsKeptByTheServer()
    {
        using HttpRequestMessage request = new(HttpMethod.Get, "/login");
        request.Headers.Add("Cookie", $"{UiPreference.CookieName}={UiPreference.ClassicValue}");

        HttpResponseMessage response = await _factory.CreateClient().SendAsync(request);

        string setCookie = string.Join(";", response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? values) ? values : []);
        StringAssert.Contains(setCookie, $"{UiPreference.CookieName}={UiPreference.ClassicValue}");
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
