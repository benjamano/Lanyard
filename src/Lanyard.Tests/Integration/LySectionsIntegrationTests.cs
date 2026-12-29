using System.Text.RegularExpressions;
using Lanyard.App.Components.Layout;
using Lanyard.App.Components.UI;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// The list of sections in kiosk settings, on help pages, a person's page and the training
// dashboard. lySectionList.js and lanyard-ui.css go by the classes and attributes checked here.
[TestClass]
public class LySectionsIntegrationTests
{
    // See LySkeletonIntegrationTests: a component needs the app's own services to be rendered.
    private static CustomWebApplicationFactory _factory = null!;

    [ClassInitialize]
    public static void StartHost(TestContext _)
    {
        _factory = new CustomWebApplicationFactory();
        _factory.CreateClient();
    }

    [ClassCleanup]
    public static void StopHost() => _factory.Dispose();

    private static async Task<string> RenderAsync(string? open, bool newLook, params (string Id, bool Deferred)[] sections)
    {
        using IServiceScope scope = _factory.Services.CreateScope();
        await using HtmlRenderer renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            RenderFragment children = builder =>
            {
                foreach ((string id, bool deferred) in sections)
                {
                    builder.OpenComponent<LySection>(0);
                    builder.SetKey(id);
                    builder.AddComponentParameter(1, nameof(LySection.Id), id);
                    builder.AddComponentParameter(2, nameof(LySection.Label), $"Label {id}");
                    builder.AddComponentParameter(3, nameof(LySection.Deferred), deferred);
                    builder.AddComponentParameter(4, nameof(LySection.ChildContent), (RenderFragment)(b => b.AddContent(0, $"Body {id}")));
                    builder.CloseComponent();
                }
            };

            RenderFragment component = builder =>
            {
                builder.OpenComponent<LySections>(0);
                builder.AddComponentParameter(1, nameof(LySections.Value), open);
                builder.AddComponentParameter(2, nameof(LySections.AriaLabel), "Kiosk settings");
                builder.AddComponentParameter(3, nameof(LySections.ChildContent), children);
                builder.CloseComponent();
            };

            ParameterView cascade = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(CascadingValue<UiPreference>.Value)] = new UiPreference(newLook),
                [nameof(CascadingValue<UiPreference>.ChildContent)] = component
            });

            return (await renderer.RenderComponentAsync<CascadingValue<UiPreference>>(cascade)).ToHtmlString();
        });
    }

    // A page that doesn't bind Value and draws itself again, as one does whenever somebody types in a box.
    private sealed class Page : ComponentBase
    {
        public static Page Current { get; private set; } = null!;

        public LySections Sections { get; private set; } = null!;

        protected override void OnInitialized() => Current = this;

        public void Draw() => StateHasChanged();

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<LySections>(0);
            builder.AddComponentParameter(1, nameof(LySections.AriaLabel), "Party settings");
            builder.AddComponentParameter(2, nameof(LySections.ChildContent), (RenderFragment)(b =>
            {
                foreach (string id in new[] { "rooms", "timings" })
                {
                    b.OpenComponent<LySection>(0);
                    b.SetKey(id);
                    b.AddComponentParameter(1, nameof(LySection.Id), id);
                    b.AddComponentParameter(2, nameof(LySection.Label), $"Label {id}");
                    b.AddComponentParameter(3, nameof(LySection.ChildContent), (RenderFragment)(x => x.AddContent(0, id)));
                    b.CloseComponent();
                }
            }));
            builder.AddComponentReferenceCapture(3, x => Sections = (LySections)x);
            builder.CloseComponent();
        }
    }

    [TestMethod]
    public async Task TheChosenSection_StaysOpenWhenThePageIsDrawnAgain()
    {
        using IServiceScope scope = _factory.Services.CreateScope();
        await using HtmlRenderer renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());

        string html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            HtmlRootComponent root = await renderer.RenderComponentAsync<CascadingValue<UiPreference>>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(CascadingValue<UiPreference>.Value)] = new UiPreference(true),
                [nameof(CascadingValue<UiPreference>.ChildContent)] = (RenderFragment)(b =>
                {
                    b.OpenComponent<Page>(0);
                    b.CloseComponent();
                })
            }));
            await Page.Current.Sections.OpenAsync("timings");
            Page.Current.Draw();

            return root.ToHtmlString();
        });

        CollectionAssert.AreEqual(new[] { "timings" }, Shown(html));
    }

    // The address the way a browser keeps it: every move is told to whoever listens.
    private sealed class Address : NavigationManager
    {
        public List<string> Pushed { get; } = [];

        // On a slow connection the browser's word that it has moved comes later.
        public bool Slow { get; init; }

        public Address(string start) => Initialize("http://localhost/", start);

        protected override void NavigateToCore(string uri, NavigationOptions options)
        {
            Pushed.Add(ToAbsoluteUri(uri).PathAndQuery);

            if (!Slow)
            {
                Move(uri);
            }
        }

        // Back, Forward, or a link.
        public void Move(string uri)
        {
            Uri = ToAbsoluteUri(uri).AbsoluteUri;
            NotifyLocationChanged(isInterceptedLink: false);
        }
    }

    private sealed class WithAddress(IServiceProvider services, NavigationManager address) : IServiceProvider
    {
        public object? GetService(Type type) => type == typeof(NavigationManager) ? address : services.GetService(type);
    }

    // Three sections kept in ?tab=, opened at an address and then used. Gives back what each step showed.
    private static async Task<(string[] Open, string[] Told, Address Address)> UseAsync(Address address, bool newLook, params Func<LySections, Address, Task>[] steps)
    {
        using IServiceScope scope = _factory.Services.CreateScope();
        await using HtmlRenderer renderer = new(new WithAddress(scope.ServiceProvider, address), scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
        List<string> told = [];

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            LySections sections = null!;

            RenderFragment component = builder =>
            {
                builder.OpenComponent<LySections>(0);
                builder.AddComponentParameter(1, nameof(LySections.Query), "tab");
                builder.AddComponentParameter(2, nameof(LySections.IdPrefix), "user-");
                builder.AddComponentParameter(3, nameof(LySections.ValueChanged), EventCallback.Factory.Create<string?>(told, x => told.Add(x ?? "none")));
                builder.AddComponentParameter(4, nameof(LySections.ChildContent), (RenderFragment)(b =>
                {
                    foreach (string id in new[] { "details", "rota", "danger" })
                    {
                        b.OpenComponent<LySection>(0);
                        b.SetKey(id);
                        b.AddComponentParameter(1, nameof(LySection.Id), $"user-{id}");
                        b.AddComponentParameter(2, nameof(LySection.Label), $"Label {id}");
                        b.AddComponentParameter(3, nameof(LySection.ChildContent), (RenderFragment)(x => x.AddContent(0, id)));
                        b.CloseComponent();
                    }
                }));
                builder.AddComponentReferenceCapture(5, x => sections = (LySections)x);
                builder.CloseComponent();
            };

            HtmlRootComponent root = await renderer.RenderComponentAsync<CascadingValue<UiPreference>>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(CascadingValue<UiPreference>.Value)] = new UiPreference(newLook),
                [nameof(CascadingValue<UiPreference>.ChildContent)] = component
            }));

            List<string> open = [Open(root.ToHtmlString(), newLook)];

            foreach (Func<LySections, Address, Task> step in steps)
            {
                await step(sections, address);
                open.Add(Open(root.ToHtmlString(), newLook));
            }

            return (open.ToArray(), told.ToArray(), address);
        });
    }

    private static string Open(string html, bool newLook) => newLook
        ? Marked(html)
        : Regex.Match(html, "<fluent-tablist[^>]*activeid=\"user-(\\w+)\"").Groups[1].Value;

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task WithAQuery_TheAddressOpensASection_AndChoosingOneGoesInIt(bool newLook)
    {
        (string[] open, string[] told, Address address) = await UseAsync(new Address("http://localhost/manage/users/1?location=2&tab=rota"), newLook,
            (sections, _) => sections.OpenAsync("user-danger"),
            (sections, _) => sections.OpenAsync("user-danger"),
            (_, address) => { address.Move("/manage/users/1?location=2&tab=rota"); return Task.CompletedTask; });

        Assert.AreEqual("rota danger danger rota", string.Join(" ", open));
        Assert.AreEqual("/manage/users/1?location=2&tab=danger", string.Join(" ", address.Pushed), "Choosing the open one adds nothing.");
        Assert.AreEqual("user-rota", told[^1], "The page is told when Back opens another.");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task WithAQuery_AnUnknownSectionOpensTheFirst_AndLeavesTheAddressAlone(bool newLook)
    {
        (string[] open, _, Address address) = await UseAsync(new Address("http://localhost/manage/users/1?tab=nothing"), newLook,
            (sections, _) => sections.OpenAsync("user-details"),
            (sections, _) => sections.OpenAsync("user-rota"),
            (_, address) => { address.Move("/manage/users/1"); return Task.CompletedTask; });

        Assert.AreEqual("details details rota details", string.Join(" ", open));
        Assert.AreEqual("/manage/users/1?tab=rota", string.Join(" ", address.Pushed));
    }

    // Two taps before the browser has said anything about the first.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task WithAQuery_OnASlowConnection_TheLastChoiceStays(bool newLook)
    {
        Address slow = new("http://localhost/manage/users/1?tab=details") { Slow = true };
        (string[] open, _, _) = await UseAsync(slow, newLook,
            (sections, _) => sections.OpenAsync("user-rota"),
            (sections, _) => sections.OpenAsync("user-details"),
            (_, address) => { address.Move(address.Pushed[0]); return Task.CompletedTask; },
            (_, address) => { address.Move(address.Pushed[1]); return Task.CompletedTask; },
            (_, address) => { address.Move(address.Pushed[0]); return Task.CompletedTask; });

        Assert.AreEqual("details rota details details details rota", string.Join(" ", open), "The last is Back, once both have arrived.");
        Assert.AreEqual("/manage/users/1?tab=rota /manage/users/1?tab=details", string.Join(" ", slow.Pushed));
    }

    // The page is about to go: opening its first section on the way out would load it for nothing.
    [TestMethod]
    public async Task WithAQuery_LeavingThePageChangesNothing()
    {
        (string[] open, string[] told, _) = await UseAsync(new Address("http://localhost/manage/users/1?tab=rota"), newLook: true,
            (_, address) => { address.Move("/manage/users"); return Task.CompletedTask; });

        Assert.AreEqual("rota rota", string.Join(" ", open));
        Assert.IsEmpty(told);
    }

    private static string[] Listed(string html) =>
        [.. Regex.Matches(html, "class=\"ly-section-item\".*?Label (\\w+)", RegexOptions.Singleline).Select(m => m.Groups[1].Value)];

    private static string[] Shown(string html) =>
        [.. Regex.Matches(html, "<div class=\"ly-section-panel\" id=\"(\\w+)\"(?! hidden)").Select(m => m.Groups[1].Value)];

    private static string Marked(string html) =>
        Regex.Match(html, "class=\"ly-section-item\"[^>]*aria-current=\"true\".*?Label (\\w+)", RegexOptions.Singleline).Groups[1].Value;

    [TestMethod]
    public async Task ListsEverySectionInOrder_AndShowsOnlyTheOpenOne()
    {
        string html = await RenderAsync("music", newLook: true, ("general", false), ("music", true), ("security", true));

        CollectionAssert.AreEqual(new[] { "general", "music", "security" }, Listed(html));
        CollectionAssert.AreEqual(new[] { "music" }, Shown(html));
        Assert.AreEqual("music", Marked(html));
        StringAssert.Contains(html, "aria-label=\"Kiosk settings\"");
        StringAssert.Contains(html, "<span class=\"ly-sr-only\">Section: </span>Label music");
    }

    // A help topic for a feature the company has off: the link names a section that isn't there.
    [TestMethod]
    [DataRow(null)]
    [DataRow("clips")]
    public async Task OpensTheFirstSection_WhenNoneOrAMissingOneIsAskedFor(string? open)
    {
        string html = await RenderAsync(open, newLook: true, ("general", true), ("music", true));

        CollectionAssert.AreEqual(new[] { "general" }, Shown(html));
        Assert.AreEqual("general", Marked(html));
        StringAssert.Contains(html, "Body general");
    }

    [TestMethod]
    public async Task ADeferredSectionIsOnlyDrawnWhileItIsOpen()
    {
        string html = await RenderAsync("general", newLook: true, ("general", true), ("music", true), ("security", false));

        Assert.DoesNotContain("Body music", html);
        StringAssert.Contains(html, "Body security");
    }

    [TestMethod]
    public async Task TheButtonOpensTheListItNames()
    {
        string html = await RenderAsync(null, newLook: true, ("general", true), ("music", true));

        string target = Regex.Match(html, "popovertarget=\"([^\"]+)\"").Groups[1].Value;
        Assert.AreNotEqual(string.Empty, target);
        StringAssert.Contains(html, $"class=\"ly-section-pop\" id=\"{target}\" popover=\"auto\"");
    }

    [TestMethod]
    public async Task OneSectionOnItsOwn_HasNoList()
    {
        string html = await RenderAsync(null, newLook: true, ("general", true));

        Assert.IsEmpty(Listed(html));
        StringAssert.Contains(html, "Body general");
    }

    [TestMethod]
    public async Task InTheClassicLook_IsFluentTabs()
    {
        string html = await RenderAsync("music", newLook: false, ("general", false), ("music", false));

        StringAssert.Contains(html, "<fluent-tablist");
        Assert.DoesNotContain("ly-section", html);
    }
}
