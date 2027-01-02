#nullable enable

using Lanyard.Application.Services;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.VideoStreaming;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Clients;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Automation;

// Who may run a rule from a dashboard button, and which rule it runs.
[TestClass]
public class AutomationButtonServiceTests
{
    private const int Company = 3;
    private const int OtherCompany = 4;
    private const string Token = "the screen's token";

    private readonly Guid _screen = Guid.NewGuid();
    private readonly Guid _rule = Guid.NewGuid();
    private readonly DbContextOptions<ApplicationDbContext> _options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
    private readonly Mock<ISecurityService> _security = new();
    private readonly Mock<IKioskSessionService> _sessions = new();
    private readonly Mock<IAutomationEngineService> _engine = new();
    private readonly List<AutomationButtonRunRequest> _ran = [];

    private ButtonWidget _widget = null!;
    private AutomationButtonService _service = null!;

    [TestInitialize]
    public async Task Setup()
    {
        _widget = new()
        {
            Id = Guid.NewGuid(), ActionType = ButtonActionType.RunAutomationRule, AutomationRuleId = _rule, KioskAudience = KioskWidgetAudience.Always, UsableSignedOut = true
        };

        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.Clients.Add(new Client { Id = _screen, Name = "Reception", CompanyId = Company });
            ctx.Dashboards.Add(new Dashboard { Id = Guid.NewGuid(), Name = "Controls", CompanyId = Company, IsActive = true, Widgets = [_widget] });
            ctx.AutomationRules.Add(new AutomationRule { Id = _rule, CompanyId = Company, Name = "Birthday", IsActive = true, IsEnabled = true });
            await ctx.SaveChangesAsync();
        }

        _engine.Setup(e => e.RunFromButtonAsync(Capture.In(_ran))).ReturnsAsync(Result<AutomationButtonRunResult>.Ok(new AutomationButtonRunResult(AutomationButtonOutcome.Ran)));
        _security.Setup(s => s.GetCurrentUserProfileAsync()).ReturnsAsync(Result<UserProfile>.Fail("Nobody"));

        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(_options));
        Mock<IVideoStreamTokenService> tokens = new();
        tokens.Setup(t => t.ValidateViewerToken(_screen, Token)).Returns(true);

        _service = new(factory.Object, _engine.Object, new DashboardPressCheck(_security.Object, tokens.Object, _sessions.Object), NullLogger<AutomationButtonService>.Instance);
    }

    private WidgetPress Away => new(_widget.Id);

    private void SignIn(string role)
    {
        _security.Setup(s => s.IsUserLoggedIn()).ReturnsAsync(true);
        _security.Setup(s => s.IsCurrentUserInRoleAsync(role)).ReturnsAsync(true);
        _security.Setup(s => s.GetCurrentUserProfileAsync()).ReturnsAsync(Result<UserProfile>.Ok(new UserProfile { FirstName = "Sam", LastName = "Taylor", UserName = "sam" }));
    }

    private async Task ChangeAsync(Action<ButtonWidget> change)
    {
        await using ApplicationDbContext ctx = new(_options);
        change(await ctx.Set<ButtonWidget>().SingleAsync());
        await ctx.SaveChangesAsync();
    }

    [TestMethod]
    [DataRow("Admin", true)]
    [DataRow("Manager", true)]
    [DataRow("CanManageDmxSystems", true)]
    [DataRow("Staff", false)]
    public async Task SignedIn_ItTakesARoleForIt(string role, bool may)
    {
        SignIn(role);

        Assert.AreEqual(may, await _service.CanPressAsync(_widget, Away));
        Assert.AreEqual(may, (await _service.PressAsync(Away)).IsSuccess);
        Assert.HasCount(may ? 1 : 0, _ran);

        if (may)
        {
            Assert.AreEqual(new AutomationButtonRunRequest(_rule, Company, "Button pressed by Sam Taylor"), _ran[0]);
        }
    }

    // Even where the widget says it can be used before sign-in.
    [TestMethod]
    public async Task NobodySignedIn_IsAlwaysRefused()
    {
        WidgetPress onKiosk = new(_widget.Id, _screen, Token);

        Assert.IsFalse(await _service.CanPressAsync(_widget, onKiosk));
        Assert.AreEqual(DashboardPressCheck.SignInFirst, (await _service.PressAsync(onKiosk)).Error);
        Assert.AreEqual(DashboardPressCheck.SignInAgain, (await _service.PressAsync(Away)).Error);
        Assert.IsEmpty(_ran);
    }

    [TestMethod]
    public async Task AnybodySignedInOnTheKiosk_MayPress_UntilTheyArent()
    {
        KioskPage page = (await KioskSignInFixture.CreateAsync()).Sessions.OpenPage(_screen, 0, Token);
        KioskSession? session = new(Guid.NewGuid(), page.Screen, Company, 1, "amy", "Amy C.", KioskSignInMethod.Pin, DateTime.UtcNow, DateTime.UtcNow);
        _sessions.Setup(s => s.CheckAsync(page)).ReturnsAsync(() => session);

        Assert.IsTrue((await _service.PressAsync(new(_widget.Id, Page: page))).IsSuccess);
        Assert.AreEqual("Button pressed by Amy C.", _ran.Single().Label);

        session = null;

        Assert.IsFalse((await _service.PressAsync(new(_widget.Id, Page: page))).IsSuccess);
        Assert.HasCount(1, _ran);
    }

    // What the page was drawn with doesn't count, only what is saved.
    [TestMethod]
    public async Task OnlyASavedButtonForARule_RunsOne()
    {
        SignIn("Admin");

        await ChangeAsync(w => w.AutomationRuleId = null);
        Assert.IsFalse((await _service.PressAsync(Away)).IsSuccess);

        await ChangeAsync(w => (w.AutomationRuleId, w.ActionType) = (_rule, ButtonActionType.RunLightingScene));
        Assert.IsFalse((await _service.PressAsync(Away)).IsSuccess);

        await ChangeAsync(w => (w.IsActive, w.ActionType) = (false, ButtonActionType.RunAutomationRule));
        Assert.IsFalse((await _service.PressAsync(Away)).IsSuccess);

        Assert.IsEmpty(_ran);
    }

    [TestMethod]
    public async Task OnAnotherCompanysKiosk_IsRefused()
    {
        SignIn("Admin");

        await using (ApplicationDbContext ctx = new(_options))
        {
            (await ctx.Clients.SingleAsync()).CompanyId = OtherCompany;
            await ctx.SaveChangesAsync();
        }

        Assert.IsFalse((await _service.PressAsync(new(_widget.Id, _screen, Token))).IsSuccess);
        Assert.IsEmpty(_ran);
    }

    [TestMethod]
    public async Task WhatToDraw_IsTheCompanysOwn()
    {
        Assert.AreEqual(new RuleButton("Birthday", true, false), (await _service.GetAsync(_rule, Company)).Data);
        Assert.IsNull((await _service.GetAsync(_rule, OtherCompany)).Data!.Name);

        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.AppSettings.Add(new AppSetting { Id = Guid.NewGuid(), CompanyId = Company, Key = "AutomationEngine.Enabled", Value = "true" });
            await ctx.SaveChangesAsync();
        }

        Assert.IsTrue((await _service.GetAsync(_rule, Company)).Data!.AutomationOn);
    }

    [TestMethod]
    public void ItIsRedrawn_WhenItsOwnRuleStartsStopsOrIsSwitched_UntilItStopsWatching()
    {
        int changed = 0;
        IDisposable watching = _service.Watch(_rule, () => changed++);

        _engine.Raise(e => e.OnButtonRunChanged += null, _rule);
        _engine.Raise(e => e.OnRulesChanged += null);
        _engine.Raise(e => e.OnButtonRunChanged += null, Guid.NewGuid());
        Assert.AreEqual(2, changed);

        watching.Dispose();
        _engine.Raise(e => e.OnButtonRunChanged += null, _rule);
        _engine.Raise(e => e.OnRulesChanged += null);
        Assert.AreEqual(2, changed);
    }
}
