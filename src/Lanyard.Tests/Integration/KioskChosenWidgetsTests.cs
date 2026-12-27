using System.Security.Claims;
using Lanyard.App.Components.Dashboards;
using Lanyard.App.Components.Dashboards.Widgets;
using Lanyard.App.Components.Kiosk;
using Lanyard.App.Components.Kiosk.Show;
using Lanyard.App.Components.Kiosk.SignIn;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Checklists;
using Lanyard.Application.Services.Projection.Bindings;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Checklists;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;
using Lanyard.Tests.Services.Clients;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// What of a dashboard is on a kiosk screen before anybody signs in on it, and what may be used then.
[TestClass]
public class KioskChosenWidgetsTests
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

    private static async Task<KioskAccess> AccessAsync(KioskSignInFixture f, KioskPage page, bool hasInput = true, KioskSignInMode mode = KioskSignInMode.ChosenWidgets)
    {
        KioskSignInScreen screen = (await f.Sessions.GetScreenAsync(f.KioskId, 0)).Data! with { Mode = mode, HasInput = hasInput };

        return new KioskAccess(screen, page, f.Sessions.Current(page), f.Sessions, () => { });
    }

    private sealed class WithService(IServiceProvider rest, object service, Type type) : IServiceProvider
    {
        public object? GetService(Type wanted) => wanted == type ? service : rest.GetService(wanted);
    }

    // What somebody ticked while signed in can be unticked there, by whoever is at the screen next.
    [TestMethod]
    [DataRow(ChecklistCompletionMethod.Kiosk, true)]
    [DataRow(ChecklistCompletionMethod.Phone, false)]
    public async Task AChecklistCard_LetsAPersonsTickBeTakenBack_WhenItWasMadeOnAKiosk(ChecklistCompletionMethod method, bool canUndo)
    {
        ChecklistTickView tick = new(Guid.NewGuid(), "amy", "Amy F.", DateTime.UtcNow, method, null, null);
        ChecklistRunView run = new(Guid.NewGuid(), Guid.NewGuid(), "Opening", null, DateOnly.FromDateTime(DateTime.UtcNow), null, default, 1, 1, true, null,
            [new ChecklistItemView(Guid.NewGuid(), "Check the fridge", null, default, null, tick)]);
        Mock<IChecklistRunService> runs = new();
        runs.Setup(x => x.GetCardAsync(It.IsAny<Guid>(), It.IsAny<int>())).ReturnsAsync(Result<ChecklistRunView?>.Ok(run));
        runs.Setup(x => x.CanTickOnKioskAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<Guid>())).ReturnsAsync(Result<bool>.Ok(true));

        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        await using HtmlRenderer renderer = new(new WithService(scope.ServiceProvider, runs.Object, typeof(IChecklistRunService)), scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
        ChecklistCardWidget widget = new() { ChecklistCardChecklistId = Guid.NewGuid(), ChecklistCardAllowKioskTicking = true };

        string html = await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<CascadingValue<KioskViewContext>>(ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["Value"] = new KioskViewContext(Guid.NewGuid(), "token"),
            ["ChildContent"] = (RenderFragment)(builder =>
            {
                builder.OpenComponent<RenderChecklistCardWidget>(0);
                builder.AddAttribute(1, nameof(RenderChecklistCardWidget.Widget), widget);
                builder.AddAttribute(2, nameof(RenderChecklistCardWidget.CompanyId), (int?)ApplicationDbContext.SeedPlay2DayCompanyId);
                builder.CloseComponent();
            })
        }))).ToHtmlString());

        StringAssert.Contains(html, "Ticked by Amy F.");
        Assert.AreEqual(canUndo, !System.Text.RegularExpressions.Regex.IsMatch(html, "<input[^>]*type=\"checkbox\"[^>]*disabled"), html);
    }

    private static TextAreaWidget Text(string content, KioskWidgetAudience audience, bool usable = false) =>
        new() { Content = content, GridW = 4, GridH = 2, KioskAudience = audience, UsableSignedOut = usable, EditableOnKiosk = true };

    private static async Task<string> RenderAsync(KioskAccess? access, bool? preview, params DashboardWidget[] widgets)
    {
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        ((IHostEnvironmentAuthenticationStateProvider)scope.ServiceProvider.GetRequiredService<AuthenticationStateProvider>())
            .SetAuthenticationState(Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity()))));
        await using HtmlRenderer renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());

        RenderFragment grid = builder =>
        {
            builder.OpenComponent<DashboardGrid>(0);
            builder.AddAttribute(1, nameof(DashboardGrid.Widgets), widgets.ToList());
            builder.AddAttribute(2, nameof(DashboardGrid.CompanyId), (int?)ApplicationDbContext.SeedPlay2DayCompanyId);
            builder.AddAttribute(3, nameof(DashboardGrid.KioskSignedIn), preview);
            builder.CloseComponent();
        };
        RenderFragment inAccess = builder =>
        {
            builder.OpenComponent<CascadingValue<KioskAccess?>>(0);
            builder.AddAttribute(1, "Value", access);
            builder.AddAttribute(2, "ChildContent", grid);
            builder.CloseComponent();
        };

        return await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<CascadingValue<KioskScreen>>(ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["Value"] = new KioskScreen(Guid.NewGuid(), "token"),
            ["ChildContent"] = inAccess
        }))).ToHtmlString());
    }

    private static DashboardWidget[] OneOfEach() =>
        [Text("Staffonly", KioskWidgetAudience.SignedIn), Text("Everybody", KioskWidgetAudience.Always), Text("Welcome", KioskWidgetAudience.SignedOut)];

    private static void AssertShows(string html, params string[] expected) =>
        CollectionAssert.AreEqual(expected, new[] { "Staffonly", "Everybody", "Welcome" }.Where(x => html.Contains(x)).ToArray());

    [TestMethod]
    public async Task OnlyWhatIsForWhoeverIsThere_IsInThePage()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Page();

        AssertShows(await RenderAsync(await AccessAsync(f, page), null, OneOfEach()), "Everybody", "Welcome");

        await f.SignInAsync(page, f.Amy);
        AssertShows(await RenderAsync(await AccessAsync(f, page), null, OneOfEach()), "Staffonly", "Everybody");

        // Only a screen set to Show chosen widgets has the choice.
        AssertShows(await RenderAsync(await AccessAsync(f, page, mode: KioskSignInMode.HideEverything), null, OneOfEach()), "Staffonly", "Everybody", "Welcome");

        // Neither a kiosk without sign-in nor a home screen takes any notice.
        AssertShows(await RenderAsync(null, null, OneOfEach()), "Staffonly", "Everybody", "Welcome");

        // The designer's two views.
        AssertShows(await RenderAsync(null, false, OneOfEach()), "Everybody", "Welcome");
        AssertShows(await RenderAsync(null, true, OneOfEach()), "Staffonly", "Everybody");
    }

    [TestMethod]
    public async Task BeforeSignIn_AWidgetIsOnlyToLookAt_UnlessItMayBeUsed()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Page();
        KioskAccess signedOut = await AccessAsync(f, page);

        string html = await RenderAsync(signedOut, null, Text("Prices", KioskWidgetAudience.Always));
        Assert.Contains("ks-look", html);
        Assert.DoesNotContain(">Edit<", html);

        html = await RenderAsync(signedOut, null, Text("Prices", KioskWidgetAudience.Always, usable: true));
        Assert.DoesNotContain("ks-look", html);
        Assert.Contains(">Edit<", html);

        // Nothing to press it with.
        Assert.DoesNotContain("ks-look", await RenderAsync(await AccessAsync(f, page, hasInput: false), null, Text("Prices", KioskWidgetAudience.Always)));

        await f.SignInAsync(page, f.Amy);
        html = await RenderAsync(await AccessAsync(f, page), null, Text("Prices", KioskWidgetAudience.Always));
        Assert.DoesNotContain("ks-look", html);
        Assert.Contains(">Edit<", html);
    }

    [TestMethod]
    public async Task Pressing_IsCheckedAgainWhenItHappens()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Page();
        await f.SignInAsync(page, f.Amy);
        KioskAccess amys = await AccessAsync(f, page);
        KioskWidgetAccess staffOnly = new(amys, Text("", KioskWidgetAudience.SignedIn));
        KioskWidgetAccess usable = new(amys, Text("", KioskWidgetAudience.Always, usable: true));

        Assert.IsTrue(await staffOnly.AllowsAsync());
        Assert.IsTrue(await staffOnly.StaffMaySeeAsync());

        // Still drawn for Amy when the press arrives, but Ben has signed in since.
        await f.SignInAsync(page, f.Ben);
        Assert.IsFalse(await staffOnly.AllowsAsync());
        Assert.IsFalse(await staffOnly.StaffMaySeeAsync());

        KioskAccess bens = await AccessAsync(f, page);
        staffOnly = new(bens, Text("", KioskWidgetAudience.SignedIn));

        await using (ApplicationDbContext ctx = new(f.Options))
        {
            (await ctx.Users.SingleAsync(x => x.Id == f.Ben.Id)).LockoutEnd = DateTimeOffset.MaxValue;
            await ctx.SaveChangesAsync();
        }

        Assert.IsFalse(await staffOnly.AllowsAsync(), "Ben no longer works here.");
        Assert.IsFalse(await usable.AllowsAsync(), "Drawn for somebody who isn't signed in any more.");

        KioskAccess nobody = await AccessAsync(f, page);
        Assert.IsTrue(await new KioskWidgetAccess(nobody, Text("", KioskWidgetAudience.Always, usable: true)).AllowsAsync());
        Assert.IsFalse(await new KioskWidgetAccess(nobody, Text("", KioskWidgetAudience.Always)).AllowsAsync());
        Assert.IsFalse(await new KioskWidgetAccess(nobody, Text("", KioskWidgetAudience.SignedIn, usable: true)).AllowsAsync(), "It isn't even showing.");
        Assert.IsFalse(await new KioskWidgetAccess(nobody, Text("", KioskWidgetAudience.Always, usable: true)).StaffMaySeeAsync());

        KioskWidgetAccess? elsewhere = null;
        Assert.IsTrue(await elsewhere.AllowsAsync() && await elsewhere.StaffMaySeeAsync());
    }

    [TestMethod]
    public async Task APressThatCouldntBeChecked_SaysSo_ButNotOneAfterSigningOut()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Page();
        await f.SignInAsync(page, f.Amy);
        KioskSession amy = f.Sessions.Current(page)!;
        Mock<IKioskSessionService> sessions = new();
        sessions.Setup(x => x.CheckAsync(page)).ReturnsAsync((KioskSession?)null);
        sessions.Setup(x => x.Current(page)).Returns(amy);
        int said = 0;
        KioskWidgetAccess widget = new(new KioskAccess((await AccessAsync(f, page)).Screen, page, amy, sessions.Object, () => { }, () => said++), Text("", KioskWidgetAudience.SignedIn));

        Assert.IsFalse(await widget.AllowsAsync());
        Assert.AreEqual(1, said);

        sessions.Setup(x => x.Current(page)).Returns((KioskSession?)null);
        Assert.IsFalse(await widget.AllowsAsync());
        Assert.AreEqual(1, said);
    }

    [TestMethod]
    public async Task ACamera_NeverShowsBeforeSignIn_WhateverItIsSetTo()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Page();
        LiveCaptureWidget camera = new() { ClientId = f.KioskId, DeviceName = "Arenacam", GridW = 4, GridH = 3, KioskAudience = KioskWidgetAudience.Always };

        foreach (bool usable in new[] { false, true })
        {
            camera.UsableSignedOut = usable;
            string html = await RenderAsync(await AccessAsync(f, page), null, camera);
            Assert.Contains("Sign in to see this camera", html);
            Assert.DoesNotContain("Arenacam", html);
            Assert.DoesNotContain("<video", html);
        }

        await f.SignInAsync(page, f.Amy);
        Assert.Contains("<video", await RenderAsync(await AccessAsync(f, page), null, camera));
    }

    [TestMethod]
    public async Task AChildsNameInAShowsText_WaitsForSignIn()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Page();

        Assert.DoesNotContain("Avaname", await RenderSceneAsync(await AccessAsync(f, page)));
        Assert.Contains("Laser at 14:30", await RenderSceneAsync(await AccessAsync(f, page)));
        await f.SignInAsync(page, f.Amy);
        Assert.Contains("Happy birthday, Avaname!", await RenderSceneAsync(await AccessAsync(f, page)));
        Assert.Contains("Happy birthday, Avaname!", await RenderSceneAsync(null), "A screen without sign-in is as it was.");
    }

    private static async Task<string> RenderSceneAsync(KioskAccess? access)
    {
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        await using HtmlRenderer renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
        ShowScene scene = new()
        {
            Layers = [new ShowSceneLayer
            {
                IsActive = true,
                Slot = 0,
                Kind = SceneLayerKind.Title,
                SettingsJson = SceneLayerSettingsJson.Serialize(new TitleLayerSettings { Title = "{party.welcome} {party.child-name}", Subtitle = "{party.next-up}" })
            }]
        };
        RenderFragment stage = builder =>
        {
            builder.OpenComponent<SceneStage>(0);
            builder.AddAttribute(1, nameof(SceneStage.Scene), scene);
            builder.AddAttribute(2, nameof(SceneStage.BoundValues), (IReadOnlyDictionary<string, string>)new Dictionary<string, string>
            {
                [ProjectionBindingKeys.PartyWelcome] = "Happy birthday, Avaname!",
                [ProjectionBindingKeys.PartyChildName] = "Avaname",
                [ProjectionBindingKeys.PartyNextUp] = "Laser at 14:30"
            });
            builder.CloseComponent();
        };

        return await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<CascadingValue<KioskAccess?>>(ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["Value"] = access,
            ["ChildContent"] = stage
        }))).ToHtmlString());
    }

    [TestMethod]
    [DataRow(null, true)]
    [DataRow(0, true)]
    [DataRow(1, false)]
    public async Task Announcements_ForStaff_ShowOnlyOnceSomebodyAtThatLocationSignsIn(int? locationAlong, bool shows)
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Page();

        await using (ApplicationDbContext ctx = await _factory.Services.GetRequiredService<ISystemDbContextFactory>().CreateDbContextAsync())
        {
            if (await ctx.Locations.FindAsync(f.Location.Id) is null)
            {
                Assert.Inconclusive("The fixture's location isn't one of the seeded ones.");
            }

            ctx.Announcements.Add(new Announcement { Title = "Stafftill", Body = "x", LocationId = f.Location.Id, IsActive = true, CreateDate = DateTime.UtcNow });
            ctx.Announcements.Add(new Announcement { Title = "Otherstafftill", Body = "x", LocationId = f.Location.Id + 1, IsActive = true, CreateDate = DateTime.UtcNow });
            await ctx.SaveChangesAsync();
        }

        AnnouncementsWidget widget = new() { LocationId = locationAlong is int along ? f.Location.Id + along : null, GridW = 4, GridH = 3, KioskAudience = KioskWidgetAudience.Always };

        Assert.DoesNotContain("stafftill", (await RenderAsync(await AccessAsync(f, page), null, widget)).ToLowerInvariant());
        await f.SignInAsync(page, f.Amy);
        string html = await RenderAsync(await AccessAsync(f, page), null, widget);

        Assert.AreEqual(shows, html.Contains("Stafftill"));
        Assert.DoesNotContain("Otherstafftill", html);
    }
}
