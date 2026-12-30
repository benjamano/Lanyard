using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Lanyard.App.Components.Dashboards;
using Lanyard.App.Components.Dashboards.Designer;
using Lanyard.App.Components.Dashboards.Widgets;
using Lanyard.Application.Services;
using Lanyard.Application.Services.VideoStreaming;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.LaserGame;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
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
    public void PartyDay_ACopyStartsWithNamesAndAllergiesOff()
    {
        PartyDayWidget copy = (PartyDayWidget)DashboardWidgetCloner.Clone(new PartyDayWidget { ShowNames = true, ShowAllergies = true, ShowTimeline = true });

        Assert.IsFalse(copy.ShowNames);
        Assert.IsFalse(copy.ShowAllergies);
        Assert.IsTrue(copy.ShowTimeline);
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

    [TestMethod]
    public async Task LaserGame_CountsDownFromWhatTheKioskLastSaid()
    {
        Guid clientId = Guid.NewGuid();
        _factory.Services.GetRequiredService<ILaserGameStatusStore>().UpdateStatus(clientId, new LaserGameStatusDTO
        {
            ClientId = clientId,
            Status = GameStatus.InGame,
            TimeRemainingSeconds = 461,
            TotalTimeSeconds = 900,
            LastUpdateUtc = DateTime.UtcNow.AddMinutes(1)
        });

        string html = await RenderAsync<RenderClientZoneLaserGameStatusWidget>(new ClientZoneLaserGameStatusWidget { ClientId = clientId, ShowTimeLeft = true });

        StringAssert.Contains(html, "In game");
        StringAssert.Contains(html, ">7:41<");
        StringAssert.Contains(html, "left of 15:00");
        StringAssert.Contains(html, "width: 51%");
    }

    [TestMethod]
    [DataRow(0, false, DisplayName = "Before the box's first time")]
    [DataRow(597, true, DisplayName = "Once it has given one")]
    public async Task LaserGame_ShowsNoTime_UntilTheBoxGivesOne(int left, bool shown)
    {
        Guid clientId = Guid.NewGuid();
        _factory.Services.GetRequiredService<ILaserGameStatusStore>().UpdateStatus(clientId, new LaserGameStatusDTO
        {
            Status = GameStatus.InGame, GameMode = GameMode.FastTeam, TimeRemainingSeconds = left, TotalTimeSeconds = 600
        });

        string html = await RenderAsync<RenderClientZoneLaserGameStatusWidget>(new ClientZoneLaserGameStatusWidget { ClientId = clientId, ShowTimeLeft = true });

        Assert.Contains("In game", html);
        Assert.DoesNotContain(">0:00<", html);
        Assert.AreEqual(shown, html.Contains(">9:57<"));
        Assert.HasCount(shown ? 0 : 2, Regex.Matches(html, "is-waiting"), "The clock and bar keep their space until there's a time.");
        Assert.DoesNotContain("Next game", html);
    }

    // The kiosk never says 0 to end a game: it says the game is over. So 0 during a game is always one
    // the box hasn't given a time, even straight after another whose end was missed.
    [TestMethod]
    public async Task LaserGame_ThatRunsOut_EndsOnZero_AndTheNextOneHasNoTimeYet()
    {
        Guid clientId = Guid.NewGuid();

        async Task<string> SendAsync(int left, int waitMs)
        {
            _factory.Services.GetRequiredService<ILaserGameStatusStore>().UpdateStatus(clientId, new LaserGameStatusDTO
            {
                Status = GameStatus.InGame, TimeRemainingSeconds = left, TotalTimeSeconds = 600
            });
            await Task.Delay(waitMs);

            return await RenderAsync<RenderClientZoneLaserGameStatusWidget>(new ClientZoneLaserGameStatusWidget { ClientId = clientId, ShowTimeLeft = true });
        }

        Assert.Contains(">0:00<", await SendAsync(1, 1500), "Counted down from the last time given.");
        Assert.DoesNotContain(">0:00<", await SendAsync(0, 0), "The next game.");
    }

    // In real time, because the widget has its own timer. Nothing redraws the widget but the widget.
    [TestMethod]
    public async Task LaserGame_AScore_DoesNotPushTheClockBackUp()
    {
        Guid clientId = Guid.NewGuid();
        ILaserGameStatusStore store = _factory.Services.GetRequiredService<ILaserGameStatusStore>();
        void Send(int left, int score) => store.UpdateStatus(clientId, new LaserGameStatusDTO
        {
            Status = GameStatus.InGame, TimeRemainingSeconds = left, TotalTimeSeconds = 200, PlayerScores = [new() { GunId = 1, Score = score }]
        });

        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        await using HtmlRenderer renderer = new(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
        ClientZoneLaserGameStatusWidget widget = new() { ClientId = clientId, ShowTimeLeft = true };

        Task<HtmlRootComponent> OpenAsync() => renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<RenderClientZoneLaserGameStatusWidget>(
            ParameterView.FromDictionary(new Dictionary<string, object?> { ["Widget"] = widget })));

        async Task<(int Left, int Bar)> ReadAsync(HtmlRootComponent screen)
        {
            string html = await renderer.Dispatcher.InvokeAsync(screen.ToHtmlString);
            Match clock = Regex.Match(html, @"ly-widget-figure"">(\d+):(\d\d)<");
            return (int.Parse(clock.Groups[1].Value) * 60 + int.Parse(clock.Groups[2].Value), int.Parse(Regex.Match(html, @"width: (\d+)%").Groups[1].Value));
        }

        Send(100, 0);
        HtmlRootComponent first = await OpenAsync();
        await Task.Delay(2500);
        int before = (await ReadAsync(first)).Left;
        Assert.IsLessThan(100, before, "It counts down with nobody redrawing it.");

        Send(100, 10);
        await Task.Delay(300);
        (int left, int bar) = await ReadAsync(first);

        Assert.IsLessThanOrEqualTo(before, left);
        Assert.AreEqual(left / 2, bar, "The bar follows the same clock.");

        HtmlRootComponent second = await OpenAsync();
        Assert.IsLessThanOrEqualTo(left, (await ReadAsync(second)).Left, "Opened mid-game, after a score.");
    }

    // Opens the widget and leaves it open. Calling Redraw is what the designer does when a setting changes.
    private sealed class OpenLaserWidget(AsyncServiceScope scope, HtmlRenderer renderer) : IAsyncDisposable
    {
        private HtmlRootComponent _root;
        private Action _redraw = () => { };

        public static Task<OpenLaserWidget> OpenAsync(ClientZoneLaserGameStatusWidget widget) => OpenAsync(widget, typeof(RenderClientZoneLaserGameStatusWidget));

        public static Task<OpenLaserWidget> OpenAsync(ClientZoneLaserScoreboardWidget widget) => OpenAsync(widget, typeof(RenderClientZoneLaserScoreboardWidget));

        private static async Task<OpenLaserWidget> OpenAsync(DashboardWidget widget, Type component)
        {
            AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
            OpenLaserWidget open = new(scope, new HtmlRenderer(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>()));
            Dictionary<string, object?> parameters = new() { ["Widget"] = widget, ["Component"] = component, ["Ready"] = (Action<Action>)(redraw => open._redraw = redraw) };
            open._root = await open.Renderer.Dispatcher.InvokeAsync(() => open.Renderer.RenderComponentAsync<Page>(ParameterView.FromDictionary(parameters)));

            return open;
        }

        private HtmlRenderer Renderer => renderer;

        public Task RedrawAsync() => renderer.Dispatcher.InvokeAsync(_redraw);

        public Task<string> HtmlAsync() => renderer.Dispatcher.InvokeAsync(_root.ToHtmlString);

        public async ValueTask DisposeAsync()
        {
            await renderer.DisposeAsync();
            await scope.DisposeAsync();
        }

        private sealed class Page : ComponentBase
        {
            [Parameter] public Type Component { get; set; } = null!;
            [Parameter] public DashboardWidget Widget { get; set; } = null!;
            [Parameter] public Action<Action> Ready { get; set; } = null!;

            protected override void OnInitialized() => Ready(StateHasChanged);

            protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
            {
                builder.OpenComponent(0, Component);
                builder.AddAttribute(1, "Widget", Widget);
                builder.CloseComponent();
            }
        }
    }

    private static ILaserGameStatusStore LaserStatuses => _factory.Services.GetRequiredService<ILaserGameStatusStore>();

    private static LaserGameStatusDTO LaserStatus(GameStatus status, int left = 300) => new() { Status = status, TimeRemainingSeconds = left, TotalTimeSeconds = 600 };

    [TestMethod]
    public async Task LaserGame_SaysSo_WhenTheKioskGoesMidGame_AndCarriesOnWhenItIsBack()
    {
        Guid clientId = Guid.NewGuid();
        LaserStatuses.UpdateStatus(clientId, LaserStatus(GameStatus.InGame));
        await using OpenLaserWidget screen = await OpenLaserWidget.OpenAsync(new ClientZoneLaserGameStatusWidget { ClientId = clientId, ShowTimeLeft = true });

        LaserStatuses.RemoveStatus(clientId);
        await Task.Delay(300);
        Assert.Contains("Live scores unavailable", await screen.HtmlAsync(), "By itself.");
        await screen.RedrawAsync();
        string html = await screen.HtmlAsync();

        Assert.Contains("Live scores unavailable", html);
        Assert.Contains(">-:--<", html);
        Assert.Contains("Last update ", html);
        Assert.DoesNotContain("In game", html);

        LaserStatuses.UpdateStatus(clientId, LaserStatus(GameStatus.InGame, 290));
        await Task.Delay(300);
        html = await screen.HtmlAsync();

        Assert.Contains("In game", html);
        Assert.DoesNotContain("unavailable", html);
        Assert.MatchesRegex(@">4:(50|49)<", html);
    }

    [TestMethod]
    [DataRow(GameStatus.InGame, 5, 300, "In game")]
    [DataRow(GameStatus.InGame, 20, 300, "Live scores unavailable")]
    [DataRow(GameStatus.InGame, 80, 300, "No game status")]
    [DataRow(GameStatus.InGame, 20, 0, "In game", DisplayName = "Still waiting for the box's first time")]
    [DataRow(GameStatus.InGame, 40, 0, "Live scores unavailable", DisplayName = "Never given a time")]
    [DataRow(GameStatus.GetReady, 200, 0, "Get ready", DisplayName = "A long briefing")]
    public async Task LaserGame_GoesOutOfDate_WhenAConnectedKioskSaysNothing(GameStatus state, int seconds, int left, string expected)
    {
        Guid clientId = Guid.NewGuid();
        LaserGameStatusDTO status = LaserStatus(state, left);
        LaserStatuses.UpdateStatus(clientId, status);
        await using OpenLaserWidget screen = await OpenLaserWidget.OpenAsync(new ClientZoneLaserGameStatusWidget { ClientId = clientId, ShowTimeLeft = true });

        // The widget holds this same status, and notices by itself.
        status.LastUpdateUtc = DateTime.UtcNow.AddSeconds(-seconds);
        await Task.Delay(700);
        string html = await screen.HtmlAsync();

        Assert.Contains(expected, html);
        Assert.AreEqual(state == GameStatus.InGame && seconds < 75, html.Contains("ly-widget-time-left"));
    }

    [TestMethod]
    [DataRow(GameStatus.NotStarted)]
    [DataRow(GameStatus.GetReady)]
    public async Task LaserGame_HasNoStatus_WhenTheKioskGoesBetweenGames(GameStatus status)
    {
        Guid clientId = Guid.NewGuid();
        LaserStatuses.UpdateStatus(clientId, LaserStatus(status, 0));
        await using OpenLaserWidget screen = await OpenLaserWidget.OpenAsync(new ClientZoneLaserGameStatusWidget { ClientId = clientId, ShowTimeLeft = true });

        LaserStatuses.RemoveStatus(clientId);
        await Task.Delay(300);
        string html = await screen.HtmlAsync();

        Assert.Contains("No game status", html);
        Assert.DoesNotContain("Next game", html);
    }

    [TestMethod]
    public async Task LaserGame_DropsTheFirstKiosksGame_WhenPointedAtOneWithNoStatus()
    {
        Guid clientId = Guid.NewGuid();
        LaserStatuses.UpdateStatus(clientId, LaserStatus(GameStatus.InGame));
        ClientZoneLaserGameStatusWidget widget = new() { ClientId = clientId, ShowTimeLeft = true };
        await using OpenLaserWidget screen = await OpenLaserWidget.OpenAsync(widget);
        Assert.Contains("In game", await screen.HtmlAsync());

        widget.ClientId = Guid.NewGuid();
        await screen.RedrawAsync();
        string html = await screen.HtmlAsync();

        Assert.Contains("No game status", html);
        Assert.DoesNotContain("ly-widget-time-left", html);
    }

    [TestMethod]
    public async Task Scoreboard_SaysSo_WhenTheKioskGoesMidGame_AndCarriesOnWhenItIsBack()
    {
        Guid clientId = Guid.NewGuid();
        LaserStatuses.UpdateStatus(clientId, LaserStatus(GameStatus.InGame));
        await using OpenLaserWidget screen = await OpenLaserWidget.OpenAsync(new ClientZoneLaserScoreboardWidget { ClientId = clientId });
        Assert.DoesNotContain("unavailable", await screen.HtmlAsync());

        LaserStatuses.RemoveStatus(clientId);
        await Task.Delay(300);
        string html = await screen.HtmlAsync();
        Assert.Contains("Live scores unavailable", html);
        Assert.Contains("Last update ", html);

        LaserStatuses.UpdateStatus(clientId, LaserStatus(GameStatus.InGame, 290));
        await Task.Delay(300);
        Assert.DoesNotContain("unavailable", await screen.HtmlAsync());
    }

    [TestMethod]
    public async Task Scoreboard_KeepsAFinishedGamesScores_WhenTheKioskGoes()
    {
        Guid clientId = Guid.NewGuid();
        LaserGameStatusDTO status = LaserStatus(GameStatus.NotStarted, 0);
        (status.GameMode, status.ScoresGameMode) = (GameMode.FastSolo, GameMode.FastSolo);
        LaserStatuses.UpdateStatus(clientId, status);
        await using OpenLaserWidget screen = await OpenLaserWidget.OpenAsync(new ClientZoneLaserScoreboardWidget { ClientId = clientId });

        LaserStatuses.RemoveStatus(clientId);
        await Task.Delay(300);
        await screen.RedrawAsync();
        string html = await screen.HtmlAsync();

        Assert.Contains("laser-scoreboard-solo", html);
        Assert.DoesNotContain("unavailable", html);
    }

    // A solo game's layout shows whose game is up.
    [TestMethod]
    [DataRow(true, DisplayName = "Pointed at a kiosk with no status")]
    [DataRow(false, DisplayName = "Nothing said for over a minute")]
    public async Task Scoreboard_DropsAGameThatIsNoLongerItsOwn(bool anotherKiosk)
    {
        Guid clientId = Guid.NewGuid();
        LaserGameStatusDTO status = LaserStatus(GameStatus.InGame);
        (status.GameMode, status.ScoresGameMode, status.IsReplay) = (GameMode.FastSolo, GameMode.FastSolo, true);
        LaserStatuses.UpdateStatus(clientId, status);
        ClientZoneLaserScoreboardWidget widget = new() { ClientId = clientId };
        await using OpenLaserWidget screen = await OpenLaserWidget.OpenAsync(widget);
        Assert.Contains("laser-scoreboard-solo", await screen.HtmlAsync());

        if (anotherKiosk)
        {
            widget.ClientId = Guid.NewGuid();
            await screen.RedrawAsync();
        }
        else
        {
            status.LastUpdateUtc = DateTime.UtcNow.AddSeconds(-80);
            await Task.Delay(700);
        }

        string html = await screen.HtmlAsync();
        Assert.DoesNotContain("laser-scoreboard-solo", html);
        Assert.DoesNotContain("laser-banner", html);
    }

    [TestMethod]
    [DataRow(GameStatus.NotStarted, GameMode.FastSolo, 600, "Next game</span> Fast solo, 10 minutes<")]
    [DataRow(GameStatus.NotStarted, null, 60, "Next game</span> 1 minute<")]
    [DataRow(GameStatus.NotStarted, GameMode.FastSolo, 0, null)]
    [DataRow(GameStatus.InGame, GameMode.FastSolo, 600, null)]
    public async Task LaserGame_BetweenGames_SaysWhatTheBoxIsSetTo(GameStatus status, GameMode? mode, int seconds, string? expected)
    {
        Guid clientId = Guid.NewGuid();
        _factory.Services.GetRequiredService<ILaserGameStatusStore>().UpdateStatus(clientId, new LaserGameStatusDTO
        {
            ClientId = clientId, Status = status, GameMode = mode, TotalTimeSeconds = seconds
        });

        string html = await RenderAsync<RenderClientZoneLaserGameStatusWidget>(new ClientZoneLaserGameStatusWidget { ClientId = clientId, ShowTimeLeft = true });

        if (expected is null)
        {
            Assert.DoesNotContain("Next game", html);
        }
        else
        {
            Assert.Contains(expected, html);
        }
    }

    [TestMethod]
    public async Task LaserGame_DoesNotSayTheGameIs0MinutesLong_WhenTheLengthIsNotKnown()
    {
        Guid clientId = Guid.NewGuid();
        _factory.Services.GetRequiredService<ILaserGameStatusStore>().UpdateStatus(clientId, new LaserGameStatusDTO
        {
            ClientId = clientId, Status = GameStatus.InGame, TimeRemainingSeconds = 461, LastUpdateUtc = DateTime.UtcNow.AddMinutes(1)
        });

        string html = await RenderAsync<RenderClientZoneLaserGameStatusWidget>(new ClientZoneLaserGameStatusWidget { ClientId = clientId, ShowTimeLeft = true });

        Assert.Contains(">7:41<", html);
        Assert.DoesNotContain("0:00", html);
        Assert.DoesNotContain("ly-widget-bar", html);
    }

    [TestMethod]
    [DataRow(GameMode.FastTeam, "laser-scoreboard-red")]
    [DataRow(GameMode.StandardSolo, "laser-scoreboard-solo")]
    public async Task Scoreboard_KeepsTheLastGamesLayout_WhenTheBoxIsSetToAnotherMode(GameMode played, string expected)
    {
        Guid clientId = Guid.NewGuid();
        _factory.Services.GetRequiredService<ILaserGameStatusStore>().UpdateStatus(clientId, new LaserGameStatusDTO
        {
            ClientId = clientId, GameMode = played.IsSolo() ? GameMode.FastTeam : GameMode.StandardSolo, ScoresGameMode = played,
            PlayerScores = [new() { GunId = 1, Team = Team.Red, Score = 10 }]
        });

        Assert.Contains(expected, await RenderAsync<RenderClientZoneLaserScoreboardWidget>(new ClientZoneLaserScoreboardWidget { ClientId = clientId }));
    }

    [TestMethod]
    public async Task LaserGame_KeepsASoloScore_OutOfTheTeamColumns()
    {
        Guid clientId = Guid.NewGuid();
        DateTime now = DateTime.UtcNow;

        await using (AsyncServiceScope scope = _factory.Services.CreateAsyncScope())
        await using (ApplicationDbContext db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContextAsync())
        {
            int companyId = await db.Companies.IgnoreQueryFilters().Select(x => x.Id).FirstAsync();
            db.AddRange(
                new GameResult
                {
                    CompanyId = companyId, ClientId = clientId, PlayedAtUtc = now, StartedAtUtc = now.AddMinutes(-15), DurationSeconds = 900,
                    PlayerScores = [new() { GunId = 1, Team = Team.Red, Score = 4870 }, new() { GunId = 2, Team = Team.Green, Score = 4210 }]
                },
                new GameResult
                {
                    CompanyId = companyId, ClientId = clientId, PlayedAtUtc = now.AddHours(-1), StartedAtUtc = now.AddMinutes(-75), DurationSeconds = 900,
                    GameMode = GameMode.StandardSolo,
                    PlayerScores = [new() { GunId = 3, Team = Team.Green, Score = 2480 }, new() { GunId = 4, Team = Team.Green, Score = 1100 }]
                });
            await db.SaveChangesAsync();
        }

        string html = Regex.Replace(await RenderAsync<RenderClientZoneLaserGameStatusWidget>(new ClientZoneLaserGameStatusWidget { ClientId = clientId, ShowGameHistory = true, GameHistoryCount = 5 }), @"\s+", " ");
        MatchCollection rows = Regex.Matches(html, "<tr>.*?</tr>");

        Assert.HasCount(3, rows, "The headings and two games.");
        StringAssert.Matches(rows[1].Value, new Regex("is-red.*Red won.*<td class=\"is-winner\">4,870</td> ?<td>4,210</td>"));
        StringAssert.Matches(rows[2].Value, new Regex("colspan=\"3\".*is-solo.*won.*>Solo, 2,480</span> ?</div> ?</td>"));
        Assert.HasCount(3, Regex.Matches(rows[2].Value, "<td"), "The time, the winner across the team columns, and the players.");
    }

    [TestMethod]
    public async Task Announcements_OnASignedOutScreen_ShowOnlyWhatIsMarked_ForTheLocationPicked()
    {
        int companyId, locationId;

        await using (AsyncServiceScope scope = _factory.Services.CreateAsyncScope())
        await using (ApplicationDbContext db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContextAsync())
        {
            Location location = await db.Locations.IgnoreQueryFilters().FirstAsync(x => x.IsActive);
            (companyId, locationId) = (location.CompanyId, location.Id);
            await TestUtilities.TestFeatures.SwitchOnEverywhereAsync(db);
            db.AddRange(
                new Announcement { Id = Guid.NewGuid(), CompanyId = companyId, LocationId = locationId, Title = "Open late on Friday", Body = "Until 21:00", IsActive = true, ShowOnCustomerScreens = true, CreateDate = DateTime.UtcNow },
                new Announcement { Id = Guid.NewGuid(), CompanyId = companyId, LocationId = locationId, Title = "Staff meeting", Body = "In the office", IsActive = true, CreateDate = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        string picked = await RenderAsync<RenderAnnouncementsWidget>(new AnnouncementsWidget { LocationId = locationId }, companyId: companyId);
        StringAssert.Contains(picked, "Open late on Friday");
        Assert.DoesNotContain("Staff meeting", picked);

        string none = await RenderAsync<RenderAnnouncementsWidget>(new AnnouncementsWidget(), companyId: companyId);
        StringAssert.Contains(none, "Pick a location in the widget settings");
        Assert.DoesNotContain("Open late on Friday", none);
    }

    [TestMethod]
    public async Task Music_AsksForAKiosk()
    {
        StringAssert.Contains(await RenderAsync<RenderMusicTimelineWidget>(new MusicTimelineWidget()), "No kiosk chosen");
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
