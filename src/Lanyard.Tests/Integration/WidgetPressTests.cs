using System.Security.Claims;
using Lanyard.App.Components.Dashboards;
using Lanyard.App.Components.Dashboards.Widgets;
using Lanyard.App.Components.Kiosk.SignIn;
using Lanyard.App.Components.Kiosk.Templates;
using Lanyard.App.Components.Music;
using Lanyard.Application.Services;
using Lanyard.Application.Services.AudioClips;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Dmx;
using Lanyard.Application.Services.MusicScheduling;
using Lanyard.Application.Services.VideoStreaming;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Infrastructure.Models.Dmx;
using Lanyard.Shared.Enum;
using Lanyard.Tests.Services.Clients;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using NAudio.Wave;

namespace Lanyard.Tests.Integration;

// Pressing something on a dashboard widget: signed in as somebody who may, or on the kiosk itself.
[TestClass]
public class WidgetPressTests
{
    private const string Token = "the kiosk's token";

    private static readonly Guid Kiosk = Guid.NewGuid();

    private static readonly Guid Clip = Guid.NewGuid();

    private static readonly Guid Scene = Guid.NewGuid();

    private static CustomWebApplicationFactory _factory = null!;

    [ClassInitialize]
    public static void StartHost(TestContext _)
    {
        _factory = new CustomWebApplicationFactory();
        _factory.CreateClient();
    }

    [ClassCleanup]
    public static void StopHost() => _factory.Dispose();

    // Only what the widgets act through is stood in for.
    private sealed class Swapped(IServiceProvider services, Dictionary<Type, object> swaps) : IServiceProvider
    {
        public object? GetService(Type type) => swaps.TryGetValue(type, out object? swap) ? swap : services.GetService(type);
    }

    private sealed class Shown : ComponentBase
    {
        [Parameter] public RenderFragment? ChildContent { get; set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder) => builder.AddContent(0, ChildContent);
    }

    private sealed class Screen(IServiceProvider services, ILoggerFactory loggers) : Renderer(services, loggers)
    {
        private readonly HashSet<int> _components = [];

        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        public Task ShowAsync(RenderFragment content) => Dispatcher.InvokeAsync(() =>
            RenderRootComponentAsync(AssignRootComponentId(new Shown()), ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(Shown.ChildContent)] = content })));

        // Pressed whether or not it was drawn as pressable. One that isn't there can't be, which does nothing.
        public Task PressAsync(int button) => PressAsync(x => x is "button" or "fluent-button", button);

        // Cards and icons take presses too.
        public Task PressAsync(Func<string, bool> tag, int index) => Dispatcher.InvokeAsync(() =>
        {
            List<ulong> handlers = [.. _components.Order().SelectMany(Pressable).Where(x => tag(x.Tag)).Select(x => x.Handler)];
            return index < handlers.Count ? DispatchEventAsync(handlers[index], null, new MouseEventArgs()) : Task.CompletedTask;
        });

        public Task WithAsync<T>(Func<T, Task> act) => Dispatcher.InvokeAsync(() => act(_components.Select(x => GetComponentState(x).Component).OfType<T>().Single()));

        private List<(string Tag, ulong Handler)> Pressable(int component)
        {
            ArrayRange<RenderTreeFrame> frames = GetCurrentRenderTreeFrames(component);
            List<(string, ulong)> found = [];
            string tag = "";

            foreach (RenderTreeFrame frame in frames.Array.Take(frames.Count))
            {
                if (frame.FrameType == RenderTreeFrameType.Element)
                {
                    tag = frame.ElementName;
                }
                else if (frame.FrameType == RenderTreeFrameType.Component)
                {
                    tag = "";
                }
                else if (frame.FrameType == RenderTreeFrameType.Attribute && tag.Length > 0 && frame.AttributeName == "onclick" && frame.AttributeEventHandlerId > 0)
                {
                    found.Add((tag, frame.AttributeEventHandlerId));
                }
            }

            return found;
        }

        // Cancelled, as when prerendering: there's no browser to run anything in once it's drawn.
        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch)
        {
            for (int i = 0; i < renderBatch.UpdatedComponents.Count; i++)
            {
                _components.Add(renderBatch.UpdatedComponents.Array[i].ComponentId);
            }

            for (int i = 0; i < renderBatch.DisposedComponentIDs.Count; i++)
            {
                _components.Remove(renderBatch.DisposedComponentIDs.Array[i]);
            }

            return Task.FromCanceled(new CancellationToken(true));
        }

        protected override void HandleException(Exception exception) => throw new InvalidOperationException("The widget failed.", exception);
    }

    public enum Control { StartShow, PauseShow, ResumeShow, SkipScene, StopShow, StatusPause, StatusStop, Rule, Music, Volume, Seek, ResumeSchedule, Playlist, OneOfAllMusic, AllMusic, MoveSong, DragSong, RemoveSong, QueueSong, PlayClip, StopClip, RunScene, StopScenes, SceneButton }

    public static IEnumerable<object[]> Controls => Enum.GetValues<Control>().Select(x => new object[] { x });

    private static ButtonWidget Button(ButtonActionType action) => new() { ActionType = action, ClientId = Kiosk, ProjectionProgramId = Guid.NewGuid() };

    private static LightingScenesWidget Scenes() => new()
    {
        Id = Guid.NewGuid(), IsActive = true, ClientId = Kiosk, SceneIds = Scene.ToString(), KioskAudience = KioskWidgetAudience.Always, UsableSignedOut = true
    };

    private static ButtonWidget SceneButton() => new()
    {
        Id = Guid.NewGuid(), IsActive = true, ActionType = ButtonActionType.RunLightingScene, ClientId = Kiosk, DmxSceneId = Scene, KioskAudience = KioskWidgetAudience.Always, UsableSignedOut = true
    };

    // The real one, as it's what decides who may press a scene, over a saved dashboard.
    private static async Task<DmxSceneButtonService> SceneButtonsAsync(DashboardWidget widget, ISecurityService security, IVideoStreamTokenService tokens, List<string> did)
    {
        DbContextOptions<ApplicationDbContext> options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.Clients.Add(new Client { Id = Kiosk, Name = "Arena", CompanyId = 1 });
            ctx.Dashboards.Add(new Dashboard { Id = Guid.NewGuid(), Name = "Lights", CompanyId = 1, IsActive = true, Widgets = [widget] });
            ctx.DmxScenes.Add(new DmxScene { Id = Scene, ClientId = Kiosk, CompanyId = 1, Name = "Party", CreateByUserId = "user", Steps = [new DmxSceneStep { Id = Guid.NewGuid(), Name = "Step 1", CreateByUserId = "user" }] });
            await ctx.SaveChangesAsync();
        }

        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(x => x.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(options));

        Mock<IDmxSceneRunnerService> runner = new();
        runner.Setup(x => x.GetRunningScenes(Kiosk)).Returns([]);
        runner.Setup(x => x.GetRunningSceneIds(Kiosk)).Returns([]);
        runner.Setup(x => x.StartSceneAsync(Kiosk, Scene, null)).ReturnsAsync(() =>
        {
            did.Add("started a scene");
            return Result<bool>.Ok(true);
        });
        runner.Setup(x => x.StopAllScenesForClient(Kiosk)).Returns(() =>
        {
            did.Add("stopped the scenes");
            return Result<bool>.Ok(true);
        });

        return new(factory.Object, runner.Object, new DmxScenePresses(TimeProvider.System), new DashboardPressCheck(security, tokens, Mock.Of<IKioskSessionService>()), NullLogger<DmxSceneButtonService>.Instance);
    }

    // The widget it's on, and how it's pressed.
    private static (Type Component, DashboardWidget Widget, Func<Screen, Task> Press) On(Control control) => control switch
    {
        Control.StartShow => (typeof(RenderButtonWidget), Button(ButtonActionType.TriggerProjectionProgram), x => x.PressAsync(0)),
        Control.PauseShow => (typeof(RenderButtonWidget), Button(ButtonActionType.PauseProjectionProgram), x => x.PressAsync(0)),
        Control.ResumeShow => (typeof(RenderButtonWidget), Button(ButtonActionType.ResumeProjectionProgram), x => x.PressAsync(0)),
        Control.SkipScene => (typeof(RenderButtonWidget), Button(ButtonActionType.SkipProjectionProgramStep), x => x.PressAsync(0)),
        Control.StopShow => (typeof(RenderButtonWidget), Button(ButtonActionType.StopProjectionProgram), x => x.PressAsync(0)),
        Control.StatusPause => (typeof(RenderProjectionStatusWidget), new ProjectionStatusWidget { ClientId = Kiosk, ShowControls = true }, x => x.PressAsync(1)),
        Control.StatusStop => (typeof(RenderProjectionStatusWidget), new ProjectionStatusWidget { ClientId = Kiosk, ShowControls = true }, x => x.PressAsync(3)),
        Control.Rule => (typeof(RenderAutomationRuleStatusWidget), new AutomationRuleStatusWidget { AutomationRuleId = Guid.NewGuid() }, x => x.PressAsync(0)),
        Control.Music => (typeof(RenderMusicTimelineWidget), new MusicTimelineWidget { ClientId = Kiosk }, x => x.WithAsync<RenderMusicTimelineWidget>(_ => x.PressAsync(1))),
        Control.Volume => (typeof(RenderMusicTimelineWidget), new MusicTimelineWidget { ClientId = Kiosk, ShowVolumeAndEq = true }, x => x.WithAsync<MusicVolume>(v => v.CommitVolume(40))),
        Control.Seek => (typeof(RenderMusicTimelineWidget), new MusicTimelineWidget { ClientId = Kiosk }, x => x.WithAsync<MusicProgress>(p => p.SeekTo(30))),
        Control.ResumeSchedule => (typeof(Lanyard.App.Components.Music.Schedule.MusicScheduleStatusChip), new MusicTimelineWidget(), x => x.PressAsync(0)),
        Control.Playlist => (typeof(RenderMusicPlaylistSelectorWidget), new MusicPlaylistSelectorWidget { ClientId = Kiosk }, async x =>
        {
            // The widget's own card, then the playlist's.
            await x.PressAsync(tag => tag is not "button" and not "fluent-button" and not "svg", 1);
            await x.PressAsync(0);
        }
        ),
        Control.OneOfAllMusic => (typeof(RenderMusicKiosksOverviewWidget), new MusicKiosksOverviewWidget { ShowMasterButtons = false }, x => x.PressAsync(0)),
        Control.AllMusic => (typeof(RenderMusicKiosksOverviewWidget), new MusicKiosksOverviewWidget { ShowMasterButtons = true }, async x =>
        {
            // Pause all, then yes.
            await x.PressAsync(0);
            await x.PressAsync(0);
        }
        ),
        Control.MoveSong => (typeof(RenderMusicUpNextWidget), new MusicUpNextWidget { ClientId = Kiosk }, x => x.PressAsync(1)),
        Control.DragSong => (typeof(RenderMusicUpNextWidget), new MusicUpNextWidget { ClientId = Kiosk }, x => x.WithAsync<RenderMusicUpNextWidget>(w => w.MoveSongTo($"0|{Guid.NewGuid()}", 1))),
        Control.RemoveSong => (typeof(RenderMusicUpNextWidget), new MusicUpNextWidget { ClientId = Kiosk }, x => x.PressAsync(2)),
        Control.QueueSong => (typeof(RenderMusicSongSearchWidget), new MusicSongSearchWidget { ClientId = Kiosk, AllowOnKioskScreens = true }, x => x.PressAsync(2)),
        // Stop comes first, then the clips.
        Control.PlayClip => (typeof(RenderAudioClipSoundboardWidget), new AudioClipSoundboardWidget { ClientId = Kiosk, ClipIds = Clip.ToString() }, x => x.PressAsync(1)),
        Control.StopClip => (typeof(RenderAudioClipSoundboardWidget), new AudioClipSoundboardWidget { ClientId = Kiosk, ClipIds = Clip.ToString() }, x => x.PressAsync(0)),
        // Stop all comes first, then the scenes.
        Control.RunScene => (typeof(RenderLightingScenesWidget), Scenes(), x => x.PressAsync(1)),
        Control.StopScenes => (typeof(RenderLightingScenesWidget), Scenes(), x => x.PressAsync(0)),
        Control.SceneButton => (typeof(RenderButtonWidget), SceneButton(), x => x.PressAsync(0)),
        _ => throw new ArgumentOutOfRangeException(nameof(control))
    };

    // What it did, having been drawn and then pressed.
    private static async Task<List<string>> PressAsync(Control control, KioskScreen? kiosk, string? role = null, bool tokenStopsFirst = false, KioskWidgetAccess? access = null, int? dashboardOf = null)
    {
        List<string> did = [];
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        ClaimsIdentity who = role is null ? new() : new([new Claim(ClaimTypes.Name, "Sam"), new Claim(ClaimTypes.Role, role)], "Test");
        ((IHostEnvironmentAuthenticationStateProvider)scope.ServiceProvider.GetRequiredService<AuthenticationStateProvider>())
            .SetAuthenticationState(Task.FromResult(new AuthenticationState(new ClaimsPrincipal(who))));

        bool works = true;
        Mock<IVideoStreamTokenService> tokens = new();
        tokens.Setup(x => x.ValidateViewerToken(It.IsAny<Guid>(), It.IsAny<string?>())).Returns((Guid id, string? token) => works && id == Kiosk && token == Token);
        Dictionary<Type, object> services = Services(did);
        services[typeof(IVideoStreamTokenService)] = tokens.Object;
        services[typeof(WidgetPressCheck)] = new WidgetPressCheck(scope.ServiceProvider.GetRequiredService<ISecurityService>(), tokens.Object, scope.ServiceProvider.GetRequiredService<INotificationService>());

        await using Screen screen = new(new Swapped(scope.ServiceProvider, services), scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
        (Type component, DashboardWidget widget, Func<Screen, Task> press) = On(control);

        if (widget is LightingScenesWidget or ButtonWidget { ActionType: ButtonActionType.RunLightingScene })
        {
            services[typeof(IDmxSceneButtonService)] = await SceneButtonsAsync(widget, scope.ServiceProvider.GetRequiredService<ISecurityService>(), tokens.Object, did);
        }

        if (dashboardOf is int companyId)
        {
            Mock<IDashboardService> dashboards = new();
            dashboards.Setup(x => x.GetDashboardAsync(It.IsAny<Guid>())).ReturnsAsync(Result<Dashboard>.Ok(new Dashboard { Name = "Reception", CompanyId = companyId, Widgets = [widget] }));
            services[typeof(IDashboardService)] = dashboards.Object;
        }

        await screen.ShowAsync(builder =>
        {
            if (dashboardOf is not null)
            {
                builder.OpenComponent<RenderDashboardTemplate>(0);
                builder.AddAttribute(1, nameof(RenderDashboardTemplate.DashboardId), (Guid?)Guid.NewGuid());
                builder.AddAttribute(2, nameof(RenderDashboardTemplate.ClientId), kiosk!.ClientId);
                builder.AddAttribute(3, nameof(RenderDashboardTemplate.ViewerToken), kiosk.ViewerToken);
                builder.CloseComponent();
                return;
            }

            builder.OpenComponent<CascadingValue<KioskScreen?>>(0);
            builder.AddAttribute(1, "Value", kiosk);
            builder.AddAttribute(2, "ChildContent", (RenderFragment)(child =>
            {
                child.OpenComponent<CascadingValue<KioskWidgetAccess?>>(0);
                child.AddAttribute(1, "Value", access);
                child.AddAttribute(2, "ChildContent", (RenderFragment)(inner =>
                {
                    inner.OpenComponent(0, component);
                    inner.AddAttribute(1, control is Control.ResumeSchedule ? "ClientId" : "Widget", control is Control.ResumeSchedule ? (Guid?)Kiosk : widget);
                    inner.CloseComponent();
                }));
                child.CloseComponent();
            }));
            builder.CloseComponent();
        });

        works = !tokenStopsFirst;
        await press(screen);

        return did;
    }

    private static Dictionary<Type, object> Services(List<string> did)
    {
        Result<bool> Do(string what)
        {
            did.Add(what);
            return Result<bool>.Ok(true);
        }

        Mock<IProjectionProgramRunnerService> shows = new();
        shows.Setup(x => x.GetRunningState(Kiosk, 0)).Returns(new ProjectionRunState { RunId = Guid.NewGuid(), ClientId = Kiosk, DisplayIndex = 0, ProgramId = Guid.NewGuid(), ProgramName = "Briefing", Scenes = [], CurrentStepIndex = 0, IsPaused = false, IsTemporaryTrigger = false });
        shows.Setup(x => x.Pause(Kiosk, 0)).Returns(() => Do("paused"));
        shows.Setup(x => x.Resume(Kiosk, 0)).Returns(() => Do("resumed"));
        shows.Setup(x => x.SkipToNextStep(Kiosk, 0)).Returns(() => Do("skipped"));
        shows.Setup(x => x.Stop(Kiosk, 0, null)).Returns(() => Do("stopped"));

        Mock<IProjectionProgramService> programs = new();
        programs.Setup(x => x.TriggerProjectionProgramAsync(It.IsAny<Guid>(), Kiosk, It.IsAny<int?>())).ReturnsAsync(() => Do("started"));

        Mock<IClientService> clients = new();
        clients.Setup(x => x.GetClientFromIdAsync(Kiosk)).ReturnsAsync(Result<Client?>.Ok(new Client { Id = Kiosk, Name = "Arena", CompanyId = 1 }));
        clients.Setup(x => x.GetClientEqualiserAsync(Kiosk)).ReturnsAsync(Result<ClientEqualiserStateDTO>.Fail("Not needed here."));
        clients.Setup(x => x.CloseTemporaryProjectionWindowOnClientAsync(Kiosk, It.IsAny<int>())).ReturnsAsync(Result<bool>.Ok(true));

        AutomationRule rule = new() { Name = "Lights", IsEnabled = true };
        Mock<IAutomationRuleService> rules = new();
        rules.Setup(x => x.GetRuleAsync(It.IsAny<Guid>())).ReturnsAsync(Result<AutomationRule?>.Ok(rule));
        rules.Setup(x => x.SetRuleEnabledAsync(It.IsAny<Guid>(), false)).ReturnsAsync(() =>
        {
            did.Add("disabled");
            return Result<AutomationRule>.Ok(rule);
        });

        MusicNowPlayingSnapshot playing = MusicNowPlayingSnapshot.Empty(Kiosk) with { IsConnected = true, State = PlaybackState.Playing, Song = new MusicTrackInfo(Guid.NewGuid(), "Song", "", 120) };
        Mock<IMusicPlayerService> music = new();
        music.Setup(x => x.GetSnapshot(Kiosk)).Returns(playing);
        music.Setup(x => x.GetSnapshots(It.IsAny<IEnumerable<Guid>>())).Returns([playing]);
        music.Setup(x => x.TogglePlay(Kiosk, It.IsAny<MusicCommandSource>())).ReturnsAsync(() => Do("toggled"));
        music.Setup(x => x.Pause(Kiosk, It.IsAny<MusicCommandSource>())).ReturnsAsync(() => Do("paused all"));
        music.Setup(x => x.SetVolume(Kiosk, 40, It.IsAny<MusicCommandSource>())).ReturnsAsync(() => Do("volume"));
        music.Setup(x => x.Seek(Kiosk, 30)).ReturnsAsync(() => Do("moved"));
        music.Setup(x => x.Play(Kiosk, It.IsAny<Guid>(), It.IsAny<MusicCommandSource>())).ReturnsAsync(() => Do("played"));

        MusicTrackInfo[] added = [new(Guid.NewGuid(), "First", "", 100), new(Guid.NewGuid(), "Second", "", 100)];
        music.Setup(x => x.GetUpNext(Kiosk, It.IsAny<int>())).Returns([new MusicUpNextItem(added[0], 0), new MusicUpNextItem(added[1], 1)]);
        music.Setup(x => x.MoveInQueue(Kiosk, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<Guid>())).Returns(() => Do("moved a song"));
        music.Setup(x => x.RemoveFromQueue(Kiosk, It.IsAny<int>(), It.IsAny<Guid>())).Returns(() => Do("took a song off"));
        music.Setup(x => x.AddToQueue(Kiosk, It.IsAny<Guid>(), false)).ReturnsAsync(() =>
        {
            did.Add("queued");
            return Result<int>.Ok(1);
        });

        Mock<IAudioClipService> clips = new();
        clips.Setup(x => x.GetByIdsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<int?>())).ReturnsAsync(Result<List<AudioClip>>.Ok([new AudioClip { Id = Clip, Name = "Bell", CompanyId = 1 }]));
        Mock<IAudioClipPlaybackService> soundboard = new();
        soundboard.Setup(x => x.GetNowPlaying(Kiosk)).Returns(new AudioClipNowPlaying(Guid.NewGuid(), Clip, "Bell", AudioClipPlayStatus.Playing, DateTime.UtcNow));
        soundboard.Setup(x => x.StopAsync(Kiosk, It.IsAny<int>())).ReturnsAsync(() => Do("stopped a clip"));
        soundboard.Setup(x => x.PlayAsync(It.IsAny<AudioClipPlayRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            did.Add("played a clip");
            return Result<List<AudioClipKioskOutcome>>.Ok([new AudioClipKioskOutcome(Kiosk, "Arena", AudioClipPlayStatus.Sent, null, Guid.NewGuid())]);
        });

        Mock<IMusicService> kiosks = new();
        kiosks.Setup(x => x.SearchSongsAsync(It.IsAny<MusicSongQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<PagedResult<LibrarySong>>.Ok(new PagedResult<LibrarySong>([new LibrarySong(Guid.NewGuid(), "Song", "", 120, DateTime.UtcNow)], 1)));
        kiosks.Setup(x => x.GetKiosksAsync(It.IsAny<int?>(), It.IsAny<int?>())).ReturnsAsync(Result<IReadOnlyList<MusicKiosk>>.Ok([new MusicKiosk(Kiosk, "Arena", true)]));

        Mock<IPlaylistService> playlists = new();
        playlists.Setup(x => x.GetActivePlaylistSummariesAsync()).ReturnsAsync(Result<IEnumerable<Playlist>>.Ok([new Playlist { Id = Guid.NewGuid(), Name = "Party" }]));

        Mock<IMusicScheduleEngine> schedule = new();
        schedule.Setup(x => x.GetStatusAsync(Kiosk)).ReturnsAsync(Result<MusicScheduleKioskStatus?>.Ok(new MusicScheduleKioskStatus("Day", false, null, DateTime.UtcNow.AddDays(2))));
        schedule.Setup(x => x.ResumeScheduleAsync(Kiosk)).ReturnsAsync(() => Do("schedule"));

        return new()
        {
            [typeof(IProjectionProgramRunnerService)] = shows.Object,
            [typeof(IProjectionProgramService)] = programs.Object,
            [typeof(IClientService)] = clients.Object,
            [typeof(IAutomationRuleService)] = rules.Object,
            [typeof(IMusicPlayerService)] = music.Object,
            [typeof(IMusicService)] = kiosks.Object,
            [typeof(IAudioClipService)] = clips.Object,
            [typeof(IAudioClipPlaybackService)] = soundboard.Object,
            [typeof(IPlaylistService)] = playlists.Object,
            [typeof(IMusicScheduleEngine)] = schedule.Object
        };
    }

    [TestMethod]
    [DynamicData(nameof(Controls))]
    public async Task OnTheKiosk_ItWorks(Control control) =>
        Assert.HasCount(1, await PressAsync(control, new KioskScreen(Kiosk, Token)));

    [TestMethod]
    [DynamicData(nameof(Controls))]
    public async Task SignedInAsAnAdmin_ItWorks(Control control) =>
        Assert.HasCount(1, await PressAsync(control, kiosk: null, role: "Admin"));

    [TestMethod]
    [DynamicData(nameof(Controls))]
    public async Task NotTheKiosk_AndNotSignedIn_ItDoesNothing(Control control)
    {
        Assert.IsEmpty(await PressAsync(control, new KioskScreen(Kiosk, null)), "No token.");
        Assert.IsEmpty(await PressAsync(control, new KioskScreen(Guid.NewGuid(), Token)), "Another kiosk's token.");
        Assert.IsEmpty(await PressAsync(control, kiosk: null), "Not a kiosk.");
    }

    [TestMethod]
    [DynamicData(nameof(Controls))]
    public async Task ATokenThatStoppedWorkingSinceItWasDrawn_ItDoesNothing(Control control) =>
        Assert.IsEmpty(await PressAsync(control, new KioskScreen(Kiosk, Token), tokenStopsFirst: true));

    public static IEnumerable<object[]> SaidOnTheScreen => Controls.Where(x => (Control)x[0] is not (Control.OneOfAllMusic or Control.AllMusic or Control.QueueSong or Control.PlayClip or Control.StopClip or Control.RunScene or Control.StopScenes or Control.SceneButton));

    // The others say it in the widget.
    [TestMethod]
    [DynamicData(nameof(SaidOnTheScreen))]
    public async Task APressThatIsRefusedOnAKiosk_SaysWhyOnTheScreen(Control control)
    {
        List<string> said = [];
        await PressAsync(control, new KioskScreen(Kiosk, Token) { Say = said.Add }, tokenStopsFirst: true);

        CollectionAssert.AreEqual(new[] { KioskTextWidgetService.NotAKioskMessage }, said);
    }

    [TestMethod]
    [DataRow(1, true)]
    [DataRow(2, false)]
    public async Task AKiosksToken_IsForItsOwnCompanysDashboards(int companyId, bool works) =>
        Assert.HasCount(works ? 1 : 0, await PressAsync(Control.StartShow, new KioskScreen(Kiosk, Token), dashboardOf: companyId));

    [TestMethod]
    [DynamicData(nameof(Controls))]
    public async Task WhereStaffSignInOnTheKiosk_ItDoesNothingUntilSomebodyHas(Control control)
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskSignInScreen screen = (await f.Sessions.GetScreenAsync(f.KioskId, 0)).Data! with { Mode = KioskSignInMode.ChosenWidgets };
        KioskWidgetAccess access = new(new KioskAccess(screen, null, null, f.Sessions, () => { }), new MusicTimelineWidget());

        Assert.IsEmpty(await PressAsync(control, new KioskScreen(Kiosk, Token), access: access));
    }

    [TestMethod]
    [DataRow(Control.PauseShow, "Manager", true)]
    [DataRow(Control.PauseShow, "Staff", false)]
    [DataRow(Control.StatusPause, "Manager", true)]
    [DataRow(Control.StatusPause, "Staff", false)]
    [DataRow(Control.Rule, "Manager", false)]
    [DataRow(Control.Music, "Staff", true)]
    [DataRow(Control.RunScene, "CanManageDmxSystems", true)]
    [DataRow(Control.RunScene, "Staff", false)]
    [DataRow(Control.StopScenes, "Staff", false)]
    [DataRow(Control.SceneButton, "Manager", true)]
    [DataRow(Control.SceneButton, "Staff", false)]
    public async Task SignedIn_TheRoleDecides(Control control, string role, bool works) =>
        Assert.HasCount(works ? 1 : 0, await PressAsync(control, null, role));
}
