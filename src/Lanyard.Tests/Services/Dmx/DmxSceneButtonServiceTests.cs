using Lanyard.Application.Services;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Dmx;
using Lanyard.Application.Services.VideoStreaming;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Infrastructure.Models.Dmx;
using Lanyard.Tests.Services.Clients;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Dmx;

// Who may press a lighting scene on a dashboard, and what it does to the scenes already running.
[TestClass]
public class DmxSceneButtonServiceTests
{
    private const int Company = 3;
    private const int OtherCompany = 4;
    private const string Token = "the screen's token";

    private readonly Guid _lights = Guid.NewGuid();
    private readonly Guid _screen = Guid.NewGuid();
    private readonly ManualTime _time = new();
    private readonly DbContextOptions<ApplicationDbContext> _options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
    private readonly List<RunningDmxScene> _running = [];
    private readonly List<(Guid Scene, TimeSpan? For)> _started = [];
    private readonly Mock<ISecurityService> _security = new();
    private readonly Mock<IKioskSessionService> _sessions = new();
    private readonly Mock<IDmxSceneRunnerService> _runner = new();

    private LightingScenesWidget _widget = null!;
    private DmxSceneButtonService _service = null!;

    private sealed class ManualTime : TimeProvider
    {
        private long _ticks = 1;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    [TestInitialize]
    public async Task Setup()
    {
        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.Clients.AddRange(new Client { Id = _lights, Name = "Arena desk", CompanyId = Company }, new Client { Id = _screen, Name = "Reception", CompanyId = Company });
            _widget = new() { Id = Guid.NewGuid(), ClientId = _lights, IsActive = true };
            ctx.Dashboards.Add(new Dashboard { Id = Guid.NewGuid(), Name = "Lights", CompanyId = Company, IsActive = true, Widgets = [_widget] });
            await ctx.SaveChangesAsync();
        }

        _runner.Setup(r => r.GetRunningScenes(_lights)).Returns(() => [.. _running]);
        _runner.Setup(r => r.GetRunningSceneIds(_lights)).Returns(() => [.. _running.Select(x => x.SceneId)]);
        _runner.Setup(r => r.StopScene(It.IsAny<Guid>())).Returns((Guid id) => Result<bool>.Ok(_running.RemoveAll(x => x.SceneId == id) > 0));
        _runner.Setup(r => r.StopAllScenesForClient(_lights)).Returns(() =>
        {
            _running.Clear();
            return Result<bool>.Ok(true);
        });
        _runner.Setup(r => r.StartSceneAsync(_lights, It.IsAny<Guid>(), It.IsAny<TimeSpan?>())).ReturnsAsync((Guid _, Guid id, TimeSpan? hold) =>
        {
            _started.Add((id, hold));
            _running.RemoveAll(x => x.SceneId == id);
            _running.Add(new RunningDmxScene(id, true, hold is not null, null));
            return Result<bool>.Ok(true);
        });

        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(_options));
        Mock<IVideoStreamTokenService> tokens = new();
        tokens.Setup(t => t.ValidateViewerToken(_screen, Token)).Returns(true);

        _service = new(factory.Object, _runner.Object, new DmxScenePresses(_time), new DashboardPressCheck(_security.Object, tokens.Object, _sessions.Object), NullLogger<DmxSceneButtonService>.Instance);
    }

    private void SignIn(string role)
    {
        _security.Setup(s => s.IsUserLoggedIn()).ReturnsAsync(true);
        _security.Setup(s => s.IsCurrentUserInRoleAsync(role)).ReturnsAsync(true);
    }

    private async Task<Guid> SceneAsync(bool momentary = false, bool onWidget = true, Guid? kiosk = null, int company = Company, bool steps = true, params int[] channels)
    {
        Guid id = Guid.NewGuid();

        await using ApplicationDbContext ctx = new(_options);
        ctx.DmxScenes.Add(new DmxScene
        {
            Id = id, CompanyId = company, ClientId = kiosk ?? _lights, Name = "Party", IsMomentary = momentary, CreateByUserId = "user",
            Steps = steps ? [new DmxSceneStep { Id = Guid.NewGuid(), Name = "Step 1", StepNumber = 1, CreateByUserId = "user", ChannelValues = [.. channels.Select(c => new DmxSceneStepChannelValue { Id = Guid.NewGuid(), ChannelNumber = c, Value = 9, CreateByUserId = "user" })] }] : []
        });
        await ctx.SaveChangesAsync();

        if (onWidget)
        {
            await ChangeAsync(w => w.SetSceneIds(w.GetSceneIds().Append(id)));
        }

        return id;
    }

    private async Task ChangeAsync(Action<LightingScenesWidget> change)
    {
        await using ApplicationDbContext ctx = new(_options);
        LightingScenesWidget saved = await ctx.Set<LightingScenesWidget>().SingleAsync();
        change(saved);
        change(_widget);
        await ctx.SaveChangesAsync();
    }

    private WidgetPress Away => new(_widget.Id);

    private WidgetPress OnKiosk(string? token = Token) => new(_widget.Id, _screen, token);

    private async Task<Result<bool>> RunAsync(Guid scene, WidgetPress? press = null, bool run = true)
    {
        _time.Advance(TimeSpan.FromSeconds(1));
        return await _service.PressAsync(press ?? Away, scene, run);
    }

    [TestMethod]
    [DataRow("Admin", true)]
    [DataRow("Manager", true)]
    [DataRow("CanManageDmxSystems", true)]
    [DataRow("Staff", false)]
    [DataRow("CanControlMusic", false)]
    public async Task SignedIn_ItTakesARoleForIt(string role, bool may)
    {
        SignIn(role);
        Guid scene = await SceneAsync(channels: 1);

        Assert.AreEqual(may, await _service.CanPressAsync(_widget, Away));
        Assert.AreEqual(may, (await RunAsync(scene)).IsSuccess);
        Assert.AreEqual(may ? 1 : 0, _started.Count);

        Assert.AreEqual(may, (await _service.StopAllAsync(Away)).IsSuccess);
        Assert.AreEqual(0, _running.Count);
    }

    [TestMethod]
    [DataRow(KioskWidgetAudience.Always, true, Token, true)]
    [DataRow(KioskWidgetAudience.Always, false, Token, false)]
    [DataRow(KioskWidgetAudience.SignedIn, true, Token, false)]
    [DataRow(KioskWidgetAudience.Always, true, "made up", false)]
    [DataRow(KioskWidgetAudience.Always, true, null, false)]
    public async Task NobodySignedInOnAKiosk_OnlyIfTheWidgetAllowsIt_AndItIsTheKiosk(KioskWidgetAudience audience, bool usable, string? token, bool may)
    {
        Guid scene = await SceneAsync(channels: 1);
        await ChangeAsync(w => (w.KioskAudience, w.UsableSignedOut) = (audience, usable));

        Assert.AreEqual(may, await _service.CanPressAsync(_widget, OnKiosk(token)));
        Assert.AreEqual(may, (await RunAsync(scene, OnKiosk(token))).IsSuccess);
        Assert.AreEqual(may, (await _service.StopAllAsync(OnKiosk(token))).IsSuccess);
        Assert.AreEqual(may ? 1 : 0, _started.Count);
    }

    [TestMethod]
    public async Task NobodySignedInAwayFromAKiosk_IsRefused()
    {
        Guid scene = await SceneAsync(channels: 1);
        await ChangeAsync(w => (w.KioskAudience, w.UsableSignedOut) = (KioskWidgetAudience.Always, true));

        Assert.AreEqual(DashboardPressCheck.SignInAgain, (await RunAsync(scene)).Error);
    }

    // What the page was drawn with doesn't count, only what is saved.
    [TestMethod]
    public async Task TheSavedWidgetDecides()
    {
        Guid scene = await SceneAsync(channels: 1);
        _widget.KioskAudience = KioskWidgetAudience.Always;
        _widget.UsableSignedOut = true;

        Assert.AreEqual(DashboardPressCheck.SignInFirst, (await RunAsync(scene, OnKiosk())).Error);
    }

    [TestMethod]
    public async Task AnybodySignedInOnTheKiosk_MayPress_UntilTheyArent()
    {
        Guid scene = await SceneAsync(channels: 1);
        KioskPage page = (await KioskSignInFixture.CreateAsync()).Sessions.OpenPage(_screen, 0, Token);
        KioskSession? session = new(Guid.NewGuid(), page.Screen, Company, 1, "sam", "Sam", KioskSignInMethod.Pin, DateTime.UtcNow, DateTime.UtcNow);
        _sessions.Setup(s => s.CheckAsync(page)).ReturnsAsync(() => session);

        Assert.IsTrue((await RunAsync(scene, new(_widget.Id, Page: page))).IsSuccess);

        session = null;

        Assert.AreEqual(DashboardPressCheck.SignInFirst, (await RunAsync(scene, new(_widget.Id, Page: page), run: false)).Error);
        Assert.AreEqual(1, _running.Count);
    }

    [TestMethod]
    public async Task OnlyTheWidgetsOwnScenes_OnItsOwnKiosk()
    {
        SignIn("Admin");
        Guid notOnIt = await SceneAsync(onWidget: false, channels: 1);
        Guid elsewhere = await SceneAsync(kiosk: _screen, channels: 1);
        Guid theirs = await SceneAsync(company: OtherCompany, channels: 1);
        _running.Add(new(notOnIt, true, false, null));

        Assert.AreEqual(DmxSceneButtonService.NotOnWidget, (await RunAsync(notOnIt)).Error);
        Assert.AreEqual(DmxSceneButtonService.NotOnWidget, (await RunAsync(notOnIt, run: false)).Error);
        Assert.AreEqual(DmxSceneButtonService.SceneGone, (await RunAsync(elsewhere)).Error);
        Assert.AreEqual(DmxSceneButtonService.SceneGone, (await RunAsync(theirs)).Error);
        Assert.AreEqual(0, _started.Count);
        Assert.AreEqual(1, _running.Count);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AKioskInAnotherCompany_IsRefused(bool theLights)
    {
        Guid scene = await SceneAsync(channels: 1);
        await ChangeAsync(w => (w.KioskAudience, w.UsableSignedOut) = (KioskWidgetAudience.Always, true));

        await using (ApplicationDbContext ctx = new(_options))
        {
            (await ctx.Clients.SingleAsync(c => c.Id == (theLights ? _lights : _screen))).CompanyId = OtherCompany;
            await ctx.SaveChangesAsync();
        }

        Assert.IsFalse((await RunAsync(scene, OnKiosk())).IsSuccess);
        Assert.IsFalse((await _service.StopAllAsync(OnKiosk())).IsSuccess);
    }

    [TestMethod]
    public async Task ARemovedWidget_DoesNothing()
    {
        SignIn("Admin");
        Guid scene = await SceneAsync(channels: 1);
        await ChangeAsync(w => w.IsActive = false);

        Assert.IsFalse((await RunAsync(scene)).IsSuccess);
        Assert.IsFalse((await _service.StopAllAsync(Away)).IsSuccess);
    }

    [TestMethod]
    public async Task ASceneSharingALight_TakesOver_AndTheOthersCarryOn()
    {
        SignIn("Admin");
        Guid house = await SceneAsync(channels: [1, 2]);
        Guid floor = await SceneAsync(channels: [8, 9]);
        // Started somewhere else, and not on the widget.
        Guid wash = await SceneAsync(onWidget: false, channels: [2, 3]);
        Guid flash = await SceneAsync(momentary: true, onWidget: false, channels: [3]);
        Guid party = await SceneAsync(channels: [3, 2]);
        _running.AddRange([new(house, true, false, null), new(floor, true, false, null), new(wash, true, false, null), new(flash, true, true, null)]);

        Assert.IsTrue((await RunAsync(party)).IsSuccess);

        CollectionAssert.AreEquivalent(new[] { floor, flash, party }, _running.Select(r => r.SceneId).ToArray());
    }

    [TestMethod]
    public async Task AMomentaryScene_RunsForTheWidgetsTime_AndStopsNothing()
    {
        SignIn("Admin");
        Guid house = await SceneAsync(channels: [1, 2]);
        Guid flash = await SceneAsync(momentary: true, channels: [1, 2]);
        await ChangeAsync(w => w.MomentarySeconds = 7);

        await RunAsync(house);
        await RunAsync(flash);

        CollectionAssert.AreEquivalent(new[] { house, flash }, _running.Select(r => r.SceneId).ToArray());
        Assert.AreEqual((flash, TimeSpan.FromSeconds(7)), _started[^1]);
        Assert.AreEqual((house, null), _started[0]);
    }

    [TestMethod]
    [DataRow(true, DmxSceneButtonService.NoSteps)]
    [DataRow(false, DmxSceneButtonService.SceneGone)]
    public async Task ASceneThatCantStart_LeavesTheOthersOn(bool exists, string why)
    {
        SignIn("Admin");
        Guid house = await SceneAsync(channels: 1);
        Guid scene = await SceneAsync(steps: false);
        await RunAsync(house);

        if (!exists)
        {
            await using ApplicationDbContext ctx = new(_options);
            (await ctx.DmxScenes.SingleAsync(s => s.Id == scene)).IsActive = false;
            await ctx.SaveChangesAsync();
        }

        Assert.AreEqual(why, (await RunAsync(scene)).Error);
        Assert.AreEqual(house, _running.Single().SceneId);
    }

    [TestMethod]
    public async Task ADoublePress_CountsOnce()
    {
        SignIn("Admin");
        Guid scene = await SceneAsync(channels: 1);

        await RunAsync(scene);
        _time.Advance(TimeSpan.FromMilliseconds(200));
        Result<bool> second = await _service.PressAsync(Away, scene, run: false);
        Assert.IsTrue(second.IsSuccess);
        Assert.IsFalse(second.Data, "It did nothing, so it mustn't say it did.");
        Assert.AreEqual(1, _running.Count);

        await RunAsync(scene, run: false);
        Assert.AreEqual(0, _running.Count);
    }

    [TestMethod]
    public async Task AnAgentTurningOneOnThenOffStraightAway_TurnsItOff()
    {
        SignIn("Admin");
        Guid scene = await SceneAsync(channels: 1);

        await _service.PressAsync(Away with { IsTap = false }, scene, run: true);
        Assert.IsTrue((await _service.PressAsync(Away with { IsTap = false }, scene, run: false)).Data);

        Assert.AreEqual(0, _running.Count);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task PressedAgainWhileItIsStillStopping_StartsAgain(bool stopAll)
    {
        SignIn("Admin");
        Guid scene = await SceneAsync(channels: 1);
        await RunAsync(scene);

        async Task GoSlowly()
        {
            await Task.Delay(100);
            _running.Clear();
        }

        _runner.Setup(r => r.StopScene(scene)).Returns(() => { _ = GoSlowly(); return Result<bool>.Ok(true); });
        _runner.Setup(r => r.StopAllScenesForClient(_lights)).Returns(() => { _ = GoSlowly(); return Result<bool>.Ok(true); });

        _ = stopAll ? await _service.StopAllAsync(Away) : await RunAsync(scene, run: false);
        await RunAsync(scene);

        Assert.AreEqual(2, _started.Count);
        Assert.AreEqual(1, _running.Count);
    }

    [TestMethod]
    public async Task OneAlreadyOn_CarriesOn()
    {
        SignIn("Admin");
        Guid scene = await SceneAsync(channels: 1);

        await RunAsync(scene);
        await RunAsync(scene);

        Assert.AreEqual(1, _started.Count);
    }

    [TestMethod]
    public async Task StopAll_StopsOnesStartedElsewhereToo()
    {
        SignIn("Manager");
        _running.Add(new(Guid.NewGuid(), true, false, null));

        Assert.IsTrue((await _service.StopAllAsync(Away)).IsSuccess);
        Assert.AreEqual(0, _running.Count);
    }

    [TestMethod]
    public async Task Tiles_ComeInOrder_AndADeletedOneHasNoName()
    {
        Guid first = await SceneAsync(channels: 1);
        Guid theirs = await SceneAsync(company: OtherCompany, channels: 1);
        Guid flash = await SceneAsync(momentary: true, channels: 1);

        SceneTiles tiles = (await _service.GetTilesAsync(_lights, [flash, theirs, first], Company)).Data!;

        Assert.AreEqual("Arena desk", tiles.KioskName);
        CollectionAssert.AreEqual(new SceneTile[] { new(flash, "Party", true), new(theirs, null, false), new(first, "Party", false) }, tiles.Scenes);
    }

    private async Task<ButtonWidget> ButtonAsync(Guid? scene, int? seconds = null, Action<ButtonWidget>? change = null)
    {
        ButtonWidget button = new() { Id = Guid.NewGuid(), ActionType = ButtonActionType.RunLightingScene, ClientId = _lights, DmxSceneId = scene, MomentarySeconds = seconds };
        change?.Invoke(button);

        await using ApplicationDbContext ctx = new(_options);
        (await ctx.Dashboards.Include(d => d.Widgets).SingleAsync()).Widgets.Add(button);
        ctx.Entry(button).State = EntityState.Added;
        await ctx.SaveChangesAsync();
        return button;
    }

    [TestMethod]
    public async Task AButton_RunsItsOwnScene_AndTakesOverLikeATile()
    {
        SignIn("Manager");
        Guid house = await SceneAsync(channels: 1);
        Guid party = await SceneAsync(onWidget: false, channels: 1);
        ButtonWidget button = await ButtonAsync(party);
        await RunAsync(house);

        Assert.AreEqual(DmxSceneButtonService.NotOnWidget, (await RunAsync(house, new(button.Id))).Error);
        Assert.IsTrue((await RunAsync(party, new(button.Id))).IsSuccess);
        Assert.AreEqual(party, _running.Single().SceneId);

        Assert.IsFalse((await _service.StopAllAsync(new(button.Id))).IsSuccess, "A button only has its own scene.");
        Assert.IsTrue((await RunAsync(party, new(button.Id), run: false)).IsSuccess);
        Assert.IsEmpty(_running);
    }

    [TestMethod]
    [DataRow(null, 3)]
    [DataRow(9, 9)]
    public async Task AButtonsMomentaryScene_RunsFor3Seconds_UnlessItSays(int? set, int expected)
    {
        SignIn("Admin");
        Guid flash = await SceneAsync(momentary: true, onWidget: false, channels: 1);
        ButtonWidget button = await ButtonAsync(flash, set);

        await RunAsync(flash, new(button.Id));

        Assert.AreEqual((flash, TimeSpan.FromSeconds(expected)), _started.Single());
    }

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(false, false)]
    public async Task AButton_WithNobodySignedIn_OnlyIfItAllowsIt(bool usable, bool may)
    {
        Guid scene = await SceneAsync(onWidget: false, channels: 1);
        ButtonWidget button = await ButtonAsync(scene, change: b => (b.KioskAudience, b.UsableSignedOut) = (KioskWidgetAudience.Always, usable));

        Assert.AreEqual(may, (await RunAsync(scene, new(button.Id, _screen, Token))).IsSuccess);
        Assert.IsFalse((await RunAsync(scene, new(button.Id, _screen, "made up"))).IsSuccess);
        Assert.HasCount(may ? 1 : 0, _started);
    }

    [TestMethod]
    public async Task AButtonForSomethingElse_RunsNoScene()
    {
        SignIn("Admin");
        Guid scene = await SceneAsync(channels: 1);
        ButtonWidget button = await ButtonAsync(scene, change: b => b.ActionType = ButtonActionType.StopProjectionProgram);

        Assert.IsFalse((await RunAsync(scene, new(button.Id))).IsSuccess);
        Assert.IsEmpty(_started);
    }
}
