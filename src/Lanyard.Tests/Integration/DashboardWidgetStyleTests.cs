using Lanyard.Application.Services.VideoStreaming;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Lanyard.App.Components.Dashboards;
using Lanyard.App.Components.Dashboards.Widgets;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// Widgets in the Lanyard UI look (LyWidget): their settings still do what they did, and the
// stylesheet kiosks get matches the one the rest of the app uses.
[TestClass]
public class DashboardWidgetStyleTests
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

    private static async Task<string> RenderAsync<TComponent>(DashboardWidget widget, bool? allowTrigger = null, int? companyId = null, KioskScreen? kiosk = null) where TComponent : IComponent
    {
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        ((IHostEnvironmentAuthenticationStateProvider)scope.ServiceProvider.GetRequiredService<AuthenticationStateProvider>())
            .SetAuthenticationState(Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity()))));
        await using HtmlRenderer renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());

        Dictionary<string, object?> parameters = new() { ["Widget"] = widget };

        if (allowTrigger is bool allow)
        {
            parameters["AllowTrigger"] = allow;
        }

        if (companyId is int company)
        {
            parameters["CompanyId"] = company;
        }

        // As a kiosk's dashboard passes it down.
        Dictionary<string, object?> cascade = new()
        {
            ["Value"] = kiosk,
            ["ChildContent"] = (RenderFragment)(builder =>
            {
                builder.OpenComponent<TComponent>(0);
                builder.AddMultipleAttributes(1, parameters.Select(x => new KeyValuePair<string, object>(x.Key, x.Value!)));
                builder.CloseComponent();
            })
        };

        return await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<CascadingValue<KioskScreen?>>(ParameterView.FromDictionary(cascade))).ToHtmlString());
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, true)]
    [DataRow(false, false)]
    public async Task PartyDay_SaysThereAreAllergies_NeverWhatTheyAre(bool timeline, bool kioskIsThere)
    {
        Dashboard dashboard = new() { Id = Guid.NewGuid(), CompanyId = ApplicationDbContext.SeedPlay2DayCompanyId, Name = "Laser PC", IsActive = true };
        PartyDayWidget widget = new() { DashboardId = dashboard.Id, LocationId = ApplicationDbContext.SeedIpswichLocationId, ShowAllergies = true, ShowTimeline = timeline, Title = "Parties next door" };
        Client kiosk = new() { Id = Guid.NewGuid(), Name = "Laser PC", CompanyId = dashboard.CompanyId, LocationId = kioskIsThere ? widget.LocationId : null };

        await using (AsyncServiceScope scope = _factory.Services.CreateAsyncScope())
        {
            await using ApplicationDbContext ctx = await scope.ServiceProvider.GetRequiredService<ISystemDbContextFactory>().CreateDbContextAsync();
            Location location = await ctx.Locations.SingleAsync(x => x.Id == ApplicationDbContext.SeedIpswichLocationId);

            if (!await ctx.PartyBookings.AnyAsync())
            {
                ctx.PartyBookings.Add(new PartyBooking
                {
                    Id = Guid.NewGuid(), CompanyId = location.CompanyId, LocationId = location.Id, StartUtc = DateTime.UtcNow.AddMinutes(-20), EndUtc = DateTime.UtcNow.AddMinutes(100),
                    ChildName = "Zebedee", ContactName = "Sam", ContactPhone = "1", ExpectedChildren = 12, AllergyNotes = "Zanzibar nut"
                });
            }

            ctx.AddRange(dashboard, widget, kiosk);
            await ctx.SaveChangesAsync();
        }

        string token = _factory.Services.GetRequiredService<IVideoStreamTokenService>().IssueViewerToken(kiosk.Id);
        string html = await RenderAsync<RenderPartyDayWidget>(widget, companyId: dashboard.CompanyId, kiosk: new KioskScreen(kiosk.Id, token));

        Assert.Contains("Parties next door", html);
        Assert.AreEqual(kioskIsThere, html.Contains(">Allergies<"));
        Assert.Contains("min late", html);
        Assert.DoesNotContain("Zanzibar", html);
        Assert.DoesNotContain("Zebedee", html);
        Assert.AreEqual(timeline, html.Contains("ly-widget-party-lane"));
    }

    [TestMethod]
    [DataRow(false, @">\d{2}:\d{2}:\d{2} (am|pm)<")]
    [DataRow(true, @">\d{2}:\d{2}:\d{2}<")]
    public async Task Clock_KeepsItsOwn12Or24HourSetting(bool is24Hour, string expected)
    {
        string html = await RenderAsync<RenderDigitalClockWidget>(new DigitalClockWidget { Is24HourFormat = is24Hour, ShowDate = false, ShowMilliSeconds = false });

        StringAssert.Matches(html, new Regex(expected));
        Assert.IsFalse(html.Contains(DateTime.UtcNow.Year.ToString()), "The date is switched off.");
    }

    [TestMethod]
    public async Task Clock_ShowsTheVenuesDate_TheUkWay()
    {
        string html = await RenderAsync<RenderDigitalClockWidget>(new DigitalClockWidget { ShowDate = true });

        StringAssert.Matches(html, new Regex(@">\w+day \d{1,2} \w+ \d{4}<"));
    }

    [TestMethod]
    public async Task Button_ThatStartsAShow_HasAPlayIcon_WhenNobodyChoseOne()
    {
        string start = await RenderAsync<RenderButtonWidget>(new ButtonWidget { Label = "Play Briefing", ActionType = ButtonActionType.TriggerProjectionProgram });
        string stop = await RenderAsync<RenderButtonWidget>(new ButtonWidget { Label = "Stop", ActionType = ButtonActionType.StopProjectionProgram });

        StringAssert.Contains(start, "ly-widget-button-icon");
        StringAssert.Contains(start, "Play Briefing");
        Assert.IsFalse(stop.Contains("ly-widget-button-icon"), "Only a button that starts a show gets an icon by itself.");
    }

    [TestMethod]
    public async Task Button_WithOnlyAnIcon_StillHasAName()
    {
        string html = await RenderAsync<RenderButtonWidget>(new ButtonWidget { Label = "", Icon = "megaphone", ActionType = ButtonActionType.TriggerProjectionProgram });

        StringAssert.Contains(html, "aria-label=\"Briefing\"");
    }

    [TestMethod]
    [DataRow(ButtonAppearance.Primary, "ly-widget-button--primary")]
    [DataRow(ButtonAppearance.Outline, "ly-widget-button--outline")]
    [DataRow(ButtonAppearance.Subtle, "ly-widget-button--plain")]
    [DataRow(ButtonAppearance.Transparent, "ly-widget-button--plain ly-widget-button--still")]
    [DataRow(ButtonAppearance.Default, "ly-widget-button")]
    public async Task Button_KeepsTheStyleChosenForIt(ButtonAppearance appearance, string expected)
    {
        string html = await RenderAsync<RenderButtonWidget>(new ButtonWidget { Label = "Go", Appearance = appearance });

        StringAssert.Matches(html, new Regex($"class=\"[^\"]*{expected} ?\""));
    }

    [TestMethod]
    public async Task Button_ShowsNoIcon_OnceNoneIsChosen()
    {
        string html = await RenderAsync<RenderButtonWidget>(new ButtonWidget
        {
            Label = "Play Briefing", ActionType = ButtonActionType.TriggerProjectionProgram, Icon = DashboardButtonIcons.None
        });

        Assert.IsFalse(html.Contains("ly-widget-button-icon"));
    }

    [TestMethod]
    public async Task LiveCapture_AsksForACamera_AndNeverStartsOneInTheDesigner()
    {
        StringAssert.Contains(await RenderAsync<RenderLiveCaptureWidget>(new LiveCaptureWidget(), allowTrigger: true), "Choose a camera to show");

        string designer = await RenderAsync<RenderLiveCaptureWidget>(new LiveCaptureWidget { ClientId = Guid.NewGuid(), DeviceName = "Capture card" }, allowTrigger: false);

        StringAssert.Contains(designer, "Capture card");
        Assert.IsFalse(designer.Contains("<video"));
    }

    // Kiosk pages don't load lanyard-ui.css, so dashboard-widgets.css repeats the colours it uses.
    [TestMethod]
    public void TheWidgetColours_AreTheAppsOwn()
    {
        string css = Path.Combine(ServerFolder(), "LanyardApp", "wwwroot", "css");
        List<Dictionary<string, string>> app = TokenBlocks(File.ReadAllText(Path.Combine(css, "lanyard-ui.css")));
        List<Dictionary<string, string>> widgets = TokenBlocks(File.ReadAllText(Path.Combine(css, "dashboard-widgets.css")));

        Assert.HasCount(2, widgets);

        for (int theme = 0; theme < 2; theme++)
        {
            foreach ((string name, string value) in widgets[theme])
            {
                Assert.AreEqual(app[theme].GetValueOrDefault(name), value, $"{name} in the {(theme == 0 ? "light" : "dark")} theme");
            }
        }
    }

    // The light block, then the dark one: the first two that set --ly-canvas.
    private static List<Dictionary<string, string>> TokenBlocks(string css) =>
        [.. Regex.Matches(css, @"\{([^{}]*--ly-canvas:[^{}]*)\}")
            .Take(2)
            .Select(block => Regex.Matches(block.Groups[1].Value, @"(--ly-[\w-]+):\s*([^;]+);")
                .ToDictionary(x => x.Groups[1].Value, x => x.Groups[2].Value.Trim()))];

    private static string ServerFolder([CallerFilePath] string path = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", "..", "Lanyard.Server"));
}
