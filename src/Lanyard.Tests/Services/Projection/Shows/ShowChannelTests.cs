using Lanyard.Application.Services;
using Lanyard.Application.Services.Projection.Bindings;
using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Projection.Shows;

/// <summary>Which show a channel plays when.</summary>
[TestClass]
public class ShowChannelRulesTests
{
    private static readonly Guid Usual = Guid.NewGuid();
    private static readonly Guid Party = Guid.NewGuid();
    private static readonly Guid Late = Guid.NewGuid();

    // Saturday 28 Nov 2026.
    private static DateTime Sat(int hour, int minute = 0) => new(2026, 11, 28, hour, minute, 0);

    [TestMethod]
    public void NoSlotCovering_PlaysTheUsualShow()
    {
        ShowChannelSlot weekdays = new(Party, ShowDays.Weekdays, new(9, 0), new(17, 0));

        Assert.AreEqual(Usual, ShowChannel.Resolve(Usual, [weekdays], Sat(12)));
    }

    [TestMethod]
    public void ASlotCovers_ItsStartButNotItsEnd()
    {
        ShowChannelSlot weekend = new(Party, ShowDays.Weekends, new(10, 0), new(16, 0));

        Assert.AreEqual(Party, ShowChannel.Resolve(Usual, [weekend], Sat(10)));
        Assert.AreEqual(Usual, ShowChannel.Resolve(Usual, [weekend], Sat(16)));
        Assert.AreEqual(Usual, ShowChannel.Resolve(Usual, [weekend], Sat(9, 59)));
    }

    [TestMethod]
    public void TheFirstSlotInTheListWins()
    {
        ShowChannelSlot first = new(Party, ShowDays.Every, new(10, 0), new(16, 0));
        ShowChannelSlot second = new(Late, ShowDays.Every, new(12, 0), new(20, 0));

        Assert.AreEqual(Party, ShowChannel.Resolve(Usual, [first, second], Sat(13)));
        Assert.AreEqual(Late, ShowChannel.Resolve(Usual, [first, second], Sat(17)));
    }

    [TestMethod]
    public void ASlotPastMidnight_CoversTheNextMorningOfItsDay()
    {
        ShowChannelSlot fridayLate = new(Late, ShowDays.Friday, new(22, 0), new(2, 0));

        Assert.AreEqual(Late, ShowChannel.Resolve(Usual, [fridayLate], Sat(1, 30)), "Saturday 01:30 is still Friday night");
        Assert.AreEqual(Usual, ShowChannel.Resolve(Usual, [fridayLate], Sat(22, 30)), "but Saturday evening isn't Friday");
        Assert.AreEqual(Late, ShowChannel.Resolve(Usual, [fridayLate], new DateTime(2026, 11, 27, 23, 0, 0)));
    }

    [TestMethod]
    public void EqualStartAndEnd_IsTheWholeDay()
    {
        ShowChannelSlot saturday = new(Party, ShowDays.Saturday, new(0, 0), new(0, 0));

        Assert.AreEqual(Party, ShowChannel.Resolve(Usual, [saturday], Sat(23, 59)));
    }

    [TestMethod]
    public void NextChange_ForAWholeDaySlot_IsMidnight()
    {
        ShowChannelSlot saturday = new(Party, ShowDays.Saturday, new(10, 0), new(10, 0));
        DateTime fridayNoon = new(2026, 11, 27, 12, 0, 0);

        Assert.AreEqual((new DateTime(2026, 11, 28, 0, 0, 0), Party), ShowChannel.NextChange(Usual, [saturday], fridayNoon));
    }

    [TestMethod]
    public void NextChange_FindsWhenAndWhat()
    {
        ShowChannelSlot weekend = new(Party, ShowDays.Weekends, new(10, 0), new(16, 0));

        (DateTime At, Guid ShowId)? next = ShowChannel.NextChange(Usual, [weekend], Sat(9));
        Assert.AreEqual((Sat(10), Party), next);

        Assert.AreEqual((Sat(16), Usual), ShowChannel.NextChange(Usual, [weekend], Sat(11)));
        Assert.IsNull(ShowChannel.NextChange(Usual, [], Sat(11)));
    }
}

/// <summary>Channels, triggers and picking up after them, in the runner.</summary>
[TestClass]
public class ShowChannelRunnerTests
{
    private DbContextOptions<ApplicationDbContext> _options = null!;
    private Mock<ISystemDbContextFactory> _systemFactory = null!;
    private ShowService _shows = null!;
    private ShowPublishEvents _events = null!;
    private DateTime _now = new(2026, 11, 28, 9, 0, 0);

    [TestInitialize]
    public void Setup()
    {
        _options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        _systemFactory = new();
        _systemFactory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(_options));
        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(_options));
        _events = new ShowPublishEvents(NullLogger<ShowPublishEvents>.Instance);
        ShowLocks locks = new();
        _shows = new ShowService(factory.Object, new ShowConversionService(_systemFactory.Object, locks, _events, NullLogger<ShowConversionService>.Instance), locks, _events, NullLogger<ShowService>.Instance);
    }

    private ProjectionProgramRunnerService Runner(ISceneConditionService? conditions = null) =>
        new(_systemFactory.Object,
            new ProjectionBindingResolver([], Mock.Of<ILogger<ProjectionBindingResolver>>()),
            NullLogger<ProjectionProgramRunnerService>.Instance,
            new LaserGameStatusStore(),
            new ShowConversionService(_systemFactory.Object, new ShowLocks(), _events, NullLogger<ShowConversionService>.Instance),
            _events,
            conditions)
        {
            NothingToShowWait = TimeSpan.FromMilliseconds(50),
            VenueNow = () => _now,
        };

    private static ShowScene Text(string text, int ms = 60000) => new()
    {
        Layout = SceneLayout.Full,
        DurationMilliseconds = ms,
        IsActive = true,
        Layers = [new ShowSceneLayer { Slot = 0, Kind = SceneLayerKind.Text, IsActive = true, SettingsJson = SceneLayerSettingsJson.Serialize(new TextLayerSettings { Text = text }) }],
    };

    private async Task<Guid> ShowAsync(string name, params ShowScene[] scenes)
    {
        Guid id = (await _shows.CreateShowAsync(name, null)).Data!.Id;
        Assert.IsTrue((await _shows.SaveDraftAsync(id, scenes)).IsSuccess);
        Assert.IsTrue((await _shows.PublishAsync(id, null)).IsSuccess);
        return id;
    }

    private async Task<Guid> KioskAsync(Guid usualShow, params ClientProjectionScheduleSlot[] slots)
    {
        Guid clientId = Guid.NewGuid();
        await using ApplicationDbContext ctx = new(_options);
        ctx.Clients.Add(new Client { Id = clientId, CompanyId = 0, Name = "Kiosk" });
        ctx.ClientProjectionSettings.Add(new ClientProjectionSettings
        {
            Id = Guid.NewGuid(), ClientId = clientId, DisplayIndex = 0, ProjectionProgramId = usualShow, IsActive = true, RepeatInfinitely = true, ScheduleSlots = [.. slots],
        });
        await ctx.SaveChangesAsync();
        return clientId;
    }

    private static string? TextOn(ProjectionProgramRunnerService runner, Guid clientId) =>
        runner.GetRunningState(clientId, 0)?.CurrentScene is ShowScene scene
            ? SceneLayerSettingsJson.Deserialize<TextLayerSettings>(scene.Layers.Single().SettingsJson).Text
            : null;

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        DateTime until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < until)
        {
            if (condition()) return true;
            await Task.Delay(20);
        }
        return condition();
    }

    [TestMethod]
    public async Task TheDisplaysOwnShow_PlaysWhatItsScheduleSaysForNow()
    {
        Guid usual = await ShowAsync("Usual", Text("Usual"));
        Guid party = await ShowAsync("Party", Text("Party"));
        Guid clientId = await KioskAsync(usual, new ClientProjectionScheduleSlot { Id = Guid.NewGuid(), ProjectionProgramId = party, Days = (int)ShowDays.Weekends, StartTime = new(8, 0), EndTime = new(18, 0), IsActive = true });

        ProjectionProgramRunnerService runner = Runner();
        await runner.StartAsync(clientId, 0, usual, true, 0, false);

        Assert.IsTrue(await WaitUntilAsync(() => TextOn(runner, clientId) == "Party"));
        Assert.AreEqual(party, runner.GetRunningState(clientId, 0)!.ProgramId);
        runner.Stop(clientId, 0);
    }

    [TestMethod]
    public async Task WhenTheScheduleMovesOn_TheScreenSwitchesAtItsNextScene()
    {
        Guid usual = await ShowAsync("Usual", Text("Usual", 300));
        Guid party = await ShowAsync("Party", Text("Party"));
        Guid clientId = await KioskAsync(usual, new ClientProjectionScheduleSlot { Id = Guid.NewGuid(), ProjectionProgramId = party, Days = (int)ShowDays.Every, StartTime = new(10, 0), EndTime = new(18, 0), IsActive = true });

        ProjectionProgramRunnerService runner = Runner();
        await runner.StartAsync(clientId, 0, usual, true, 0, false);
        Assert.IsTrue(await WaitUntilAsync(() => TextOn(runner, clientId) == "Usual"));

        _now = _now.AddHours(1.5);

        Assert.IsTrue(await WaitUntilAsync(() => TextOn(runner, clientId) == "Party"));
        runner.Stop(clientId, 0);
    }

    [TestMethod]
    public async Task AfterATriggeredShow_TheChannelPicksUpWhereItWas()
    {
        Guid usual = await ShowAsync("Usual", Text("One"), Text("Two"), Text("Three"));
        Guid briefing = await ShowAsync("Briefing", Text("Briefing"));
        Guid clientId = await KioskAsync(usual);

        ProjectionProgramRunnerService runner = Runner();
        Guid ambient = (await runner.StartAsync(clientId, 0, usual, true, 0, false)).Data;
        Assert.IsTrue(await WaitUntilAsync(() => runner.GetRunningState(clientId, 0)?.StepSequence > 0));
        runner.SkipToStep(clientId, 0, 2);
        Assert.IsTrue(await WaitUntilAsync(() => TextOn(runner, clientId) == "Three"));

        // The kiosk closes the ambient window and opens the briefing.
        await runner.StartAsync(clientId, 0, briefing, false, 0, true);
        runner.Release(clientId, 0, ambient);
        Assert.IsTrue(await WaitUntilAsync(() => TextOn(runner, clientId) == "Briefing"));
        runner.Stop(clientId, 0);
        Assert.IsTrue(await WaitUntilAsync(() => runner.GetRunningState(clientId, 0) is null));

        // ...and reopens the ambient window when it's done.
        await runner.StartAsync(clientId, 0, usual, true, 0, false);

        Assert.IsTrue(await WaitUntilAsync(() => TextOn(runner, clientId) == "Three"), "picked up at scene 3, not the top");
        runner.Stop(clientId, 0);
    }

    [TestMethod]
    public async Task ATriggerThatSaysOnce_PlaysOnceEvenIfTheScreenRepeatsThatShow()
    {
        Guid briefing = await ShowAsync("Briefing", Text("Briefing", 300));
        Guid clientId = await KioskAsync(briefing);

        ProjectionProgramRunnerService runner = Runner();
        bool done = false;
        runner.OnProgramCompletedNaturally += (_, _, _) => done = true;

        runner.ExpectTrigger(clientId, 0, briefing, ShowTriggerRepeat.Once, ShowTriggerPriority.Normal);

        // The kiosk page passes the screen's own setting (repeat for ever); the trigger's wins.
        await runner.StartAsync(clientId, 0, briefing, true, 0, true);

        Assert.IsTrue(await WaitUntilAsync(() => done, 3000));
    }

    [TestMethod]
    public async Task AHighPriorityTriggeredShow_CantBeCutIntoByANormalOne()
    {
        Guid evac = await ShowAsync("Safety", Text("Safety"));
        Guid clientId = await KioskAsync(evac);

        ProjectionProgramRunnerService runner = Runner();
        runner.ExpectTrigger(clientId, 0, evac, ShowTriggerRepeat.LoopUntilStopped, ShowTriggerPriority.High);
        await runner.StartAsync(clientId, 0, evac, false, 0, true);

        Assert.IsFalse(runner.CanTrigger(clientId, 0, ShowTriggerPriority.Normal).IsSuccess);
        Assert.IsTrue(runner.CanTrigger(clientId, 0, ShowTriggerPriority.High).IsSuccess);
        Assert.IsTrue(runner.CanTrigger(clientId, 1, ShowTriggerPriority.Normal).IsSuccess, "other screens aren't affected");

        runner.Stop(clientId, 0);
    }

    [TestMethod]
    public async Task SaveSlots_RefusesATimeWithNoDays_AndTellsTheRunner()
    {
        Guid usual = await ShowAsync("Usual", Text("Usual"));
        Guid clientId = await KioskAsync(usual);
        Guid settingsId;

        await using (ApplicationDbContext ctx = new(_options))
        {
            settingsId = (await ctx.ClientProjectionSettings.SingleAsync()).Id;
        }

        Mock<IProjectionProgramRunnerService> runner = new();
        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(_options));
        ChannelScheduleService service = new(factory.Object, runner.Object, NullLogger<ChannelScheduleService>.Instance);

        Assert.IsFalse((await service.SaveSlotsAsync(settingsId, [new ClientProjectionScheduleSlot { ProjectionProgramId = usual, Days = 0 }])).IsSuccess);

        Result<bool> saved = await service.SaveSlotsAsync(settingsId, [new ClientProjectionScheduleSlot { ProjectionProgramId = usual, Days = (int)ShowDays.Monday, StartTime = new(9, 0), EndTime = new(10, 0) }]);
        Assert.IsTrue(saved.IsSuccess, saved.Error);
        runner.Verify(r => r.ChannelChanged(clientId, 0), Times.Once);

        DisplayChannel channel = (await service.GetChannelAsync(settingsId)).Data!;
        Assert.AreEqual(1, channel.Slots.Count);
    }

    [TestMethod]
    public async Task AScheduledShowThatCantPlay_GivesWayToTheUsualShow()
    {
        Guid usual = await ShowAsync("Usual", Text("Usual"));
        Guid draftOnly = (await _shows.CreateShowAsync("Not yet", null)).Data!.Id;
        Guid clientId = await KioskAsync(usual, new ClientProjectionScheduleSlot { Id = Guid.NewGuid(), ProjectionProgramId = draftOnly, Days = (int)ShowDays.Every, StartTime = new(0, 0), EndTime = new(0, 0), IsActive = true });

        ProjectionProgramRunnerService runner = Runner();
        Result<Guid> started = await runner.StartAsync(clientId, 0, usual, true, 0, false);

        Assert.IsTrue(started.IsSuccess, started.Error);
        Assert.IsTrue(await WaitUntilAsync(() => TextOn(runner, clientId) == "Usual"));
        runner.Stop(clientId, 0);
    }

    [TestMethod]
    public async Task AHighTriggerOnItsWay_StopsANormalOneCuttingIn()
    {
        Guid safety = await ShowAsync("Safety", Text("Safety"));
        Guid clientId = await KioskAsync(safety);

        ProjectionProgramRunnerService runner = Runner();
        runner.ExpectTrigger(clientId, 0, safety, ShowTriggerRepeat.Once, ShowTriggerPriority.High);

        Assert.IsFalse(runner.CanTrigger(clientId, 0, ShowTriggerPriority.Normal).IsSuccess, "the kiosk hasn't opened it yet, but it's coming");
    }

    [TestMethod]
    public async Task ATriggeredShowsPageReloading_StartsItAgainWithTheSameOptions()
    {
        Guid briefing = await ShowAsync("Briefing", Text("Briefing", 400));
        Guid clientId = await KioskAsync(briefing);

        ProjectionProgramRunnerService runner = Runner();
        bool done = false;
        runner.OnProgramCompletedNaturally += (_, _, _) => done = true;

        runner.ExpectTrigger(clientId, 0, briefing, ShowTriggerRepeat.Once, ShowTriggerPriority.High);
        Guid first = (await runner.StartAsync(clientId, 0, briefing, true, 0, true)).Data;

        // The page reloads: its run stops, and the new page starts it again as the kiosk asks.
        runner.Release(clientId, 0, first);
        Assert.IsTrue(await WaitUntilAsync(() => runner.GetRunningState(clientId, 0) is null));
        await runner.StartAsync(clientId, 0, briefing, true, 0, true);

        Assert.IsFalse(runner.CanTrigger(clientId, 0, ShowTriggerPriority.Normal).IsSuccess, "still High");
        Assert.IsTrue(await WaitUntilAsync(() => done, 3000), "still plays once and hands back");
    }

    // Which scenes can show, by their text.
    private readonly HashSet<string> _hidden = [];

    private async Task<ISceneConditionService> ConditionsAsync()
    {
        await using ApplicationDbContext ctx = new(_options);

        foreach (ShowScene scene in await ctx.ShowScenes.Include(s => s.Layers).ToListAsync())
        {
            scene.ConditionsJson = SceneLayerSettingsJson.Deserialize<TextLayerSettings>(scene.Layers.Single().SettingsJson).Text;
        }

        await ctx.SaveChangesAsync();

        Mock<ISceneConditionService> conditions = new();
        conditions.Setup(c => c.IsShownAsync(It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? text, int _, CancellationToken _) => { lock (_hidden) { return !_hidden.Contains(text!); } });
        return conditions.Object;
    }

    private void Hide(params string[] scenes)
    {
        lock (_hidden)
        {
            _hidden.Clear();
            _hidden.UnionWith(scenes);
        }
    }

    [TestMethod]
    [DataRow(false, SceneStart.PickedUp, 2)]
    [DataRow(true, SceneStart.Reached, 0)]
    public async Task PickingUp_KnowsWhatHadReallyBeenOn(bool sceneCantShowNow, SceneStart start, int index)
    {
        Guid usual = await ShowAsync("Usual", Text("One"), Text("Two"), Text("Three"));
        Guid briefing = await ShowAsync("Briefing", Text("Briefing"));
        Guid clientId = await KioskAsync(usual);
        ProjectionProgramRunnerService runner = Runner(await ConditionsAsync());
        List<ShowSceneShown> shown = [];
        runner.OnSceneShown += s => { lock (shown) { shown.Add(s); } };

        Hide("Two");
        await runner.StartAsync(clientId, 0, usual, true, 0, false);
        Assert.IsTrue(await WaitUntilAsync(() => TextOn(runner, clientId) == "One"));
        runner.SkipToNextStep(clientId, 0);
        Assert.IsTrue(await WaitUntilAsync(() => TextOn(runner, clientId) == "Three"));

        await runner.StartAsync(clientId, 0, briefing, false, 0, true);
        Assert.IsTrue(await WaitUntilAsync(() => TextOn(runner, clientId) == "Briefing"));
        runner.Stop(clientId, 0);
        Assert.IsTrue(await WaitUntilAsync(() => runner.GetRunningState(clientId, 0) is null));

        if (sceneCantShowNow)
        {
            Hide("Three");
        }

        lock (shown)
        {
            shown.Clear();
        }

        await runner.StartAsync(clientId, 0, usual, true, 0, false);
        Assert.IsTrue(await WaitUntilAsync(() => shown.Count == 1));

        Assert.AreEqual(index, shown[0].SceneIndex);
        Assert.AreEqual(start, shown[0].Start);
        CollectionAssert.AreEqual(new[] { 2, 0 }, shown[0].Before.ToArray(), "not the one that was skipped");
        runner.Stop(clientId, 0);
    }

    [TestMethod]
    public async Task AfterAServerRestart_AShowThatHadNothingToShow_StartsProperlyWhenItDoes()
    {
        Guid usual = await ShowAsync("Usual", Text("One"));
        Guid clientId = await KioskAsync(usual);
        ProjectionProgramRunnerService runner = Runner(await ConditionsAsync());
        List<ShowSceneShown> shown = [];
        runner.OnSceneShown += s => { lock (shown) { shown.Add(s); } };

        Hide("One");
        await runner.StartAsync(clientId, 0, usual, true, 0, false);
        Assert.IsTrue(await WaitUntilAsync(() => shown.Count == 1));
        Assert.IsNull(shown[0].Scene);

        Hide();
        Assert.IsTrue(await WaitUntilAsync(() => shown.Count == 2));
        Assert.AreEqual(SceneStart.Reached, shown[1].Start);
        runner.Stop(clientId, 0);
    }
}
