using System.Text.Json;
using Lanyard.Application.Services;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Infrastructure.Models.Dmx;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Automation;

[TestClass]
public class ActionRunnerTests
{
    private const int Ours = 3;
    private const int Theirs = 4;

    private sealed class SpyExecutor : IActionExecutor
    {
        public List<(AutomationRuleAction Action, Guid Trigger)> Ran { get; } = [];
        public Func<(bool, string?)> Answer { get; set; } = () => (true, null);

        public bool CanHandle(string actionType) => actionType != "Nonsense";

        public Task<(bool Success, string? ErrorMessage)> ExecuteAsync(AutomationRuleAction action, Guid triggerClientId)
        {
            Ran.Add((action, triggerClientId));
            return Task.FromResult(Answer());
        }
    }

    private sealed class ConnectedDmxExecutor(IDmxSceneRunnerService scenes, ISystemDbContextFactory factory)
        : DmxSceneControlActionExecutor(scenes, factory, NullLogger<DmxSceneControlActionExecutor>.Instance)
    {
        protected override bool IsClientConnected(string connectionId) => true;
    }

    private sealed record Ids(Guid Kiosk, Guid Playlist, Guid Show, Guid Scene, Guid Clip);

    private DbContextOptions<ApplicationDbContext> _options = null!;
    private ISystemDbContextFactory _factory = null!;
    private SpyExecutor _spy = null!;
    private Ids _ours = null!;
    private Ids _theirs = null!;

    [TestInitialize]
    public async Task Setup()
    {
        _options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

        Mock<ISystemDbContextFactory> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(_options));
        _factory = factory.Object;
        _spy = new SpyExecutor();
        _ours = await SeedAsync(Ours);
        _theirs = await SeedAsync(Theirs);
    }

    private async Task<Ids> SeedAsync(int companyId)
    {
        Ids ids = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        await using ApplicationDbContext ctx = new(_options);
        ctx.Clients.Add(new Client { Id = ids.Kiosk, CompanyId = companyId, Name = "Kiosk", MostRecentConnectionId = "connection" });
        ctx.Playlists.Add(new Playlist { Id = ids.Playlist, CompanyId = companyId, Name = "Playlist", CreateByUserId = "user" });
        ctx.ProjectionPrograms.Add(new ProjectionProgram { Id = ids.Show, CompanyId = companyId, Name = "Show", Description = "", IsActive = true });
        ctx.DmxScenes.Add(new DmxScene { Id = ids.Scene, CompanyId = companyId, ClientId = ids.Kiosk, Name = "Scene", IsActive = true, CreateByUserId = "user" });
        ctx.AudioClips.Add(new AudioClip { Id = ids.Clip, CompanyId = companyId, Name = "Clip" });
        await ctx.SaveChangesAsync();

        return ids;
    }

    private ActionRunner Runner(params IActionExecutor[] executors) =>
        new(executors.Length == 0 ? [_spy] : executors, _factory, NullLogger<ActionRunner>.Instance);

    private static string Settings(Guid kiosk, Ids things) => JsonSerializer.Serialize(new
    {
        TargetClientId = kiosk,
        PlaylistId = things.Playlist,
        ProjectionProgramId = things.Show,
        SceneId = things.Scene,
        AudioClipId = things.Clip,
    });

    public static IEnumerable<object[]> EveryType => typeof(AutomationActionTypes).GetFields()
        .Where(f => f.IsLiteral)
        .Select(f => new object[] { (string)f.GetRawConstantValue()! });

    [TestMethod]
    [DynamicData(nameof(EveryType))]
    public async Task RunAsync_OwnKioskAndThings_RunsTheExecutor(string actionType)
    {
        Guid source = Guid.NewGuid();

        Result<bool> result = await Runner().RunAsync(new ActionRequest(actionType, Settings(_ours.Kiosk, _ours), Ours, "Test", source));

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.AreEqual(Ours, _spy.Ran.Single().Action.AutomationRule!.CompanyId);
        Assert.AreEqual(source, _spy.Ran.Single().Trigger);
    }

    [TestMethod]
    [DynamicData(nameof(EveryType))]
    public async Task RunAsync_AnotherCompanysKiosk_IsRefused(string actionType)
    {
        Result<bool> result = await Runner().RunAsync(new ActionRequest(actionType, Settings(_theirs.Kiosk, _ours), Ours, "Test"));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(0, _spy.Ran.Count);
    }

    // StopProjectionProgram names only a kiosk, so it has nothing else to check.
    [TestMethod]
    [DataRow(AutomationActionTypes.MusicControl)]
    [DataRow(AutomationActionTypes.StartProjectionProgram)]
    [DataRow(AutomationActionTypes.ProjectionProgramControl)]
    [DataRow(AutomationActionTypes.DmxSceneControl)]
    [DataRow(AutomationActionTypes.PlayAudioClip)]
    public async Task RunAsync_AnotherCompanysPlaylistShowSceneOrClip_IsRefused(string actionType)
    {
        Result<bool> result = await Runner().RunAsync(new ActionRequest(actionType, Settings(_ours.Kiosk, _theirs), Ours, "Test"));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(0, _spy.Ran.Count);
    }

    [TestMethod]
    [DataRow(AutomationActionTypes.MusicControl)]
    [DataRow(AutomationActionTypes.StartProjectionProgram)]
    [DataRow(AutomationActionTypes.ProjectionProgramControl)]
    [DataRow(AutomationActionTypes.DmxSceneControl)]
    [DataRow(AutomationActionTypes.PlayAudioClip)]
    public async Task RunAsync_DeletedPlaylistShowSceneOrClip_IsRefused(string actionType)
    {
        await using (ApplicationDbContext ctx = new(_options))
        {
            (await ctx.Playlists.SingleAsync(x => x.Id == _ours.Playlist)).DeleteDate = DateTime.UtcNow;
            (await ctx.ProjectionPrograms.SingleAsync(x => x.Id == _ours.Show)).IsActive = false;
            (await ctx.DmxScenes.SingleAsync(x => x.Id == _ours.Scene)).IsActive = false;
            (await ctx.AudioClips.SingleAsync(x => x.Id == _ours.Clip)).DeleteDate = DateTime.UtcNow;
            await ctx.SaveChangesAsync();
        }

        Result<bool> result = await Runner().RunAsync(new ActionRequest(actionType, Settings(_ours.Kiosk, _ours), Ours, "Test"));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(0, _spy.Ran.Count);
    }

    [TestMethod]
    [DataRow("Nonsense", "{}")]
    [DataRow(AutomationActionTypes.MusicControl, "not json")]
    [DataRow(AutomationActionTypes.MusicControl, "{}")]
    public async Task RunAsync_SettingsThatMakeNoSense_Fails(string actionType, string settings)
    {
        Result<bool> result = await Runner().RunAsync(new ActionRequest(actionType, settings, Ours, "Test"));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(0, _spy.Ran.Count);
    }

    [TestMethod]
    public async Task RunAsync_ExecutorFailsOrThrows_ReturnsTheReason()
    {
        ActionRequest request = new(AutomationActionTypes.MusicControl, Settings(_ours.Kiosk, _ours), Ours, "Test");

        _spy.Answer = () => (false, "Client not connected");
        Assert.AreEqual("Client not connected", (await Runner().RunAsync(request)).Error);

        _spy.Answer = () => throw new InvalidOperationException("boom");
        StringAssert.Contains((await Runner().RunAsync(request)).Error, "boom");
    }

    [TestMethod]
    public async Task RunAsync_RealDmxExecutor_StartsTheSceneWithNoRule()
    {
        Mock<IDmxSceneRunnerService> scenes = new();
        scenes.Setup(s => s.StartSceneAsync(_ours.Kiosk, _ours.Scene, null)).ReturnsAsync(Result<bool>.Ok(true));

        Result<bool> result = await Runner(new ConnectedDmxExecutor(scenes.Object, _factory))
            .RunAsync(new ActionRequest(AutomationActionTypes.DmxSceneControl, Settings(_ours.Kiosk, _ours), Ours, "Test"));

        Assert.IsTrue(result.IsSuccess, result.Error);
        scenes.Verify(s => s.StartSceneAsync(_ours.Kiosk, _ours.Scene, null), Times.Once);
    }

    [TestMethod]
    public async Task DmxExecutor_ActionWithoutItsRuleLoaded_StillLooksTheCompanyUp()
    {
        Guid ruleId = Guid.NewGuid();

        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.AutomationRules.Add(new AutomationRule { Id = ruleId, CompanyId = Theirs, Name = "Rule" });
            await ctx.SaveChangesAsync();
        }

        Mock<IDmxSceneRunnerService> scenes = new(MockBehavior.Strict);

        (bool success, string? error) = await new ConnectedDmxExecutor(scenes.Object, _factory).ExecuteAsync(
            new AutomationRuleAction { AutomationRuleId = ruleId, ActionType = AutomationActionTypes.DmxSceneControl, ParametersJson = Settings(_ours.Kiosk, _ours) },
            Guid.Empty);

        Assert.IsFalse(success);
        Assert.AreEqual("The action's kiosk belongs to a different company", error);
    }
}
