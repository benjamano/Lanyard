using Lanyard.App.Components.UI;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// The switch My shifts uses for its sections: which one is pressed, and the number on one of them.
[TestClass]
public class LySegmentedIntegrationTests
{
    private static CustomWebApplicationFactory _factory = null!;

    [ClassInitialize]
    public static void StartHost(TestContext _)
    {
        _factory = new CustomWebApplicationFactory();
        _factory.CreateClient();
    }

    [ClassCleanup]
    public static void StopHost() => _factory.Dispose();

    private static async Task<string> RenderAsync(int openShifts)
    {
        using IServiceScope scope = _factory.Services.CreateScope();
        await using HtmlRenderer renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());

        IReadOnlyList<(string Value, string Label, string? Icon)> options = [("shifts", "Shifts", null), ("open", "Open shifts", null)];
        Func<string, int> countFor = x => x == "open" ? openShifts : 0;

        return await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<LySegmented<string>>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Options"] = options,
                ["Value"] = "open",
                ["Fill"] = true,
                ["CountFor"] = countFor
            }))).ToHtmlString());
    }

    [TestMethod]
    public async Task ACount_IsShownOnItsOwnChoice_AndReadOut()
    {
        string html = await RenderAsync(openShifts: 3);
        string[] buttons = html.Split("<button")[1..];

        Assert.IsFalse(buttons[0].Contains("ly-count"), "Shifts has nothing to count.");
        StringAssert.Contains(buttons[1], "ly-count");
        StringAssert.Contains(buttons[1], ", 3 available");
        StringAssert.Contains(buttons[0], "aria-pressed=\"false\"");
        StringAssert.Contains(buttons[1], "aria-pressed=\"true\"");
    }

    [TestMethod]
    public async Task OutlinedChoices_KeepTheirNames_WhenAPhoneShowsOnlyIcons()
    {
        using IServiceScope scope = _factory.Services.CreateScope();
        await using HtmlRenderer renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
        IReadOnlyList<(bool Value, string Label, string? Icon)> options = [(false, "List", "rows-3"), (true, "Calendar", "calendar")];

        string html = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<LySegmented<bool>>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Options"] = options,
                ["Value"] = true,
                ["Outlined"] = true
            }))).ToHtmlString());

        StringAssert.Contains(html, "<span class=\"ly-segmented-label\">List</span>");
        StringAssert.Contains(html, "<span class=\"ly-segmented-label\">Calendar</span>");
        StringAssert.Contains(html.Split("<button")[2], "aria-pressed=\"true\"");
    }

    [TestMethod]
    public async Task NoCount_WhenThereIsNothingWaiting()
    {
        string html = await RenderAsync(openShifts: 0);

        Assert.IsFalse(html.Contains("ly-count"));
        Assert.IsFalse(html.Contains("available"));
    }
}
