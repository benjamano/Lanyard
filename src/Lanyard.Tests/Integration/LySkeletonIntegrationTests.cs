using System.Text.RegularExpressions;
using Lanyard.App.Components.Layout;
using Lanyard.App.Components.UI;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// The loading skeleton, the wrapper that picks between it and the classic spinner, and the number
// that rolls. lanyardShell.js and lanyard-ui.css go by the classes and attributes these render.
[TestClass]
public class LySkeletonIntegrationTests
{
    // _Imports.razor injects its services into every component, used or not, so a component can
    // only be rendered by a container that has them all: the app's own. One host does for the
    // whole class, because nothing here writes anything.
    private static CustomWebApplicationFactory _factory = null!;

    [ClassInitialize]
    public static void StartHost(TestContext _)
    {
        _factory = new CustomWebApplicationFactory();
        _factory.CreateClient();
    }

    [ClassCleanup]
    public static void StopHost() => _factory.Dispose();

    // Renders one component to a string, inside the look that Routes.razor would cascade to it.
    private static async Task<string> RenderAsync<TComponent>(Dictionary<string, object?> parameters, bool newLook = true)
        where TComponent : IComponent
    {
        using IServiceScope scope = _factory.Services.CreateScope();
        await using HtmlRenderer renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            RenderFragment inner = builder =>
            {
                builder.OpenComponent<TComponent>(0);
                builder.AddMultipleAttributes(1, parameters!);
                builder.CloseComponent();
            };

            ParameterView cascade = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(CascadingValue<UiPreference>.Value)] = new UiPreference(newLook),
                [nameof(CascadingValue<UiPreference>.ChildContent)] = inner
            });

            return (await renderer.RenderComponentAsync<CascadingValue<UiPreference>>(cascade)).ToHtmlString();
        });
    }

    private static int Count(string html, string cssClass) => Regex.Matches(html, $"class=\"[^\"]*\\b{Regex.Escape(cssClass)}\\b(?!-)[^\"]*\"").Count;

    private static RenderFragment Spinner => builder => builder.AddMarkupContent(0, "<p class=\"classic-spinner\">Loading...</p>");

    [TestMethod]
    public async Task Rows_DrawsOneRowEach_WithALeadingBlockWhenAsked()
    {
        string html = await RenderAsync<LySkeleton>(new() { [nameof(LySkeleton.Count)] = 3, [nameof(LySkeleton.Leading)] = true });

        Assert.AreEqual(3, Count(html, "ly-skel-row"));
        Assert.AreEqual(3, Count(html, "ly-skel-lead"));
        StringAssert.Contains(html, "ly-skel--rows");
    }

    [TestMethod]
    public async Task Rows_HaveNoLeadingBlockByDefault()
    {
        string html = await RenderAsync<LySkeleton>(new() { [nameof(LySkeleton.Count)] = 2 });

        Assert.AreEqual(2, Count(html, "ly-skel-row"));
        Assert.AreEqual(0, Count(html, "ly-skel-lead"));
    }

    [TestMethod]
    public async Task Table_HasAHeaderRowAsWellAsItsRows()
    {
        string html = await RenderAsync<LySkeleton>(new() { [nameof(LySkeleton.Shape)] = LySkeletonShape.Table, [nameof(LySkeleton.Count)] = 3 });

        Assert.AreEqual(4, Count(html, "ly-skel-tr"));
    }

    [TestMethod]
    [DataRow(LySkeletonShape.Fields, "ly-skel-field")]
    [DataRow(LySkeletonShape.Tiles, "ly-skel-tile")]
    public async Task OtherShapes_DrawTheCountAsked(LySkeletonShape shape, string cssClass)
    {
        string html = await RenderAsync<LySkeleton>(new() { [nameof(LySkeleton.Shape)] = shape, [nameof(LySkeleton.Count)] = 5 });

        Assert.AreEqual(5, Count(html, cssClass));
        StringAssert.Contains(html, $"ly-skel--{shape.ToString().ToLowerInvariant()}");
    }

    // A screen reader hears one word, not a pile of empty blocks. The label is last so that the
    // stylesheet can count the blocks from the first child.
    [TestMethod]
    public async Task SaysLoadingOnce_AndHidesTheBlocks()
    {
        string html = await RenderAsync<LySkeleton>(new() { [nameof(LySkeleton.Shape)] = LySkeletonShape.Lines, [nameof(LySkeleton.Count)] = 3, [nameof(LySkeleton.Label)] = "Loading shifts" });

        StringAssert.Contains(html, "role=\"status\"");
        Assert.HasCount(3, Regex.Matches(html, "aria-hidden=\"true\""));
        StringAssert.EndsWith(html.TrimEnd(), "<span class=\"ly-sr-only\">Loading shifts</span></div>");
    }

    [TestMethod]
    [DataRow(LySkeletonShape.Rows, true)]
    [DataRow(LySkeletonShape.Table, true)]
    [DataRow(LySkeletonShape.Fields, false)]
    [DataRow(LySkeletonShape.Lines, false)]
    public async Task Card_DrawsTheCard_FlushForListsAndTables(LySkeletonShape shape, bool flush)
    {
        string html = await RenderAsync<LySkeleton>(new() { [nameof(LySkeleton.Shape)] = shape, [nameof(LySkeleton.Card)] = true });

        Assert.AreEqual(1, Count(html, "ly-card"));
        Assert.AreEqual(flush ? 1 : 0, Count(html, "ly-card--flush"));
    }

    [TestMethod]
    public async Task WithoutCard_DrawsNoCard()
    {
        string html = await RenderAsync<LySkeleton>(new());

        Assert.AreEqual(0, Count(html, "ly-card"));
    }

    [TestMethod]
    public async Task Loading_InTheNewLook_IsTheSkeletonItDescribes_NotItsContent()
    {
        string html = await RenderAsync<LyLoading>(new()
        {
            [nameof(LyLoading.Shape)] = LySkeletonShape.Table,
            [nameof(LyLoading.Count)] = 2,
            [nameof(LyLoading.Card)] = true,
            [nameof(LyLoading.ChildContent)] = Spinner
        });

        Assert.AreEqual(3, Count(html, "ly-skel-tr"));
        Assert.AreEqual(1, Count(html, "ly-card--flush"));
        Assert.DoesNotContain("classic-spinner", html);
    }

    // The classic look loads none of the new look's styles, so nothing of the skeleton may reach it.
    [TestMethod]
    public async Task Loading_InTheClassicLook_IsOnlyItsContent()
    {
        string html = await RenderAsync<LyLoading>(new() { [nameof(LyLoading.ChildContent)] = Spinner }, newLook: false);

        Assert.AreEqual("<p class=\"classic-spinner\">Loading...</p>", html.Trim());
    }

    // lanyardShell.js reads data-ly-roll to tell a count that pops in from one that only rolls,
    // and turns the first child (the wheel).
    [TestMethod]
    [DataRow(false, "roll")]
    [DataRow(true, "pop")]
    public async Task Roll_MarksTheNumberForTheShell(bool pop, string expected)
    {
        RenderFragment seven = builder => builder.AddContent(0, 7);

        string html = await RenderAsync<LyRoll>(new() { [nameof(LyRoll.Pop)] = pop, [nameof(LyRoll.ChildContent)] = seven });

        StringAssert.Contains(html, $"data-ly-roll=\"{expected}\"");
        StringAssert.Contains(html, "<span class=\"ly-roll-wheel\">7</span>");
    }
}
