using System.Text.RegularExpressions;
using Lanyard.App.Components.UI;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// What a screen reader is given by the design system's select and page header.
[TestClass]
public class LyFieldIntegrationTests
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

    private static async Task<string> RenderAsync<TComponent>(Dictionary<string, object?> parameters) where TComponent : IComponent
    {
        using IServiceScope scope = _factory.Services.CreateScope();
        await using HtmlRenderer renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());

        return await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<TComponent>(ParameterView.FromDictionary(parameters))).ToHtmlString());
    }

    private static Dictionary<string, object?> Select(string? hint = null, string? error = null) => new()
    {
        ["Id"] = "place",
        ["Label"] = "Location",
        ["Items"] = new[] { "One", "Two" },
        ["Hint"] = hint,
        ["Error"] = error
    };

    [TestMethod]
    public async Task Select_WithAnError_IsInvalid_AndPointsAtItsMessage()
    {
        string html = await RenderAsync<LySelect<string>>(Select(hint: "Where you work", error: "Select your location."));

        StringAssert.Contains(html, "ly-field--invalid");
        StringAssert.Contains(html, "aria-invalid=\"true\"");
        StringAssert.Contains(html, "aria-describedby=\"place-hint\"");
        StringAssert.Contains(html, "id=\"place-hint\">Select your location.<");
        Assert.DoesNotContain("Where you work", html);
    }

    [TestMethod]
    public async Task Select_WithOnlyAHint_PointsAtIt_AndIsNotInvalid()
    {
        string html = await RenderAsync<LySelect<string>>(Select(hint: "Where you work"));

        StringAssert.Contains(html, "aria-describedby=\"place-hint\"");
        StringAssert.Contains(html, "id=\"place-hint\">Where you work<");
        Assert.DoesNotContain("invalid", html);
    }

    [TestMethod]
    public async Task Select_WithNeither_PointsAtNothing()
    {
        string html = await RenderAsync<LySelect<string>>(Select());

        Assert.DoesNotContain("aria-describedby", html);
        Assert.DoesNotContain("ly-hint", html);
    }

    // Before the page is live, what's chosen is only there if the HTML says so.
    [TestMethod]
    public async Task Select_MarksWhatIsChosen_InTheHtml()
    {
        Dictionary<string, object?> select = Select();
        select["SelectedValue"] = "Two";
        string html = await RenderAsync<LySelect<string>>(select);

        StringAssert.Matches(html, new Regex("<option value=\"Two\" selected"));
        Assert.AreEqual(1, Regex.Count(html, "selected"));
    }

    // The phone's top bar copies the heading's text, and a screen reader reads it as the page's name.
    [TestMethod]
    public async Task PageHeader_KeepsWhatSitsBesideTheTitle_OutOfTheHeading()
    {
        string html = await RenderAsync<LyPageHeader>(new()
        {
            ["Title"] = (RenderFragment)(b => b.AddContent(0, "Fire safety")),
            ["TitleAside"] = (RenderFragment)(b => b.AddContent(0, "Due 28 Dec"))
        });

        string heading = html[html.IndexOf("<h1", StringComparison.Ordinal)..html.IndexOf("</h1>", StringComparison.Ordinal)];

        StringAssert.Contains(heading, "Fire safety");
        Assert.DoesNotContain("Due 28 Dec", heading);
        StringAssert.Contains(html, "Due 28 Dec");
    }
}
