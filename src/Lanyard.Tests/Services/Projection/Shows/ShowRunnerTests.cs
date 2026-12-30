using Lanyard.Application.Services;
using Lanyard.Application.Services.Projection.Bindings;
using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection;
using Lanyard.Shared.Projection.Shows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Projection.Shows;

/// <summary>What the runner does with shows that steps never could: rejoining, hot-swapping, manual scenes.</summary>
[TestClass]
public class ShowRunnerTests
{
    private DbContextOptions<ApplicationDbContext> _options = null!;
    private ShowPublishEvents _events = null!;
    private ShowService _shows = null!;
    private Mock<ISystemDbContextFactory> _systemFactory = null!;

    [TestInitialize]
    public void Setup()
    {
        _options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

        _systemFactory = new();
        _systemFactory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(_options));

        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(_options));

        ShowLocks locks = new();
        _events = new ShowPublishEvents(NullLogger<ShowPublishEvents>.Instance);
        ShowConversionService conversion = new(_systemFactory.Object, locks, _events, NullLogger<ShowConversionService>.Instance);
        _shows = new ShowService(factory.Object, conversion, locks, _events, NullLogger<ShowService>.Instance);
    }

    private ProjectionProgramRunnerService CreateRunner(TimeSpan? orphanGrace = null, TimeSpan? restartGrace = null) =>
        new(
            _systemFactory.Object,
            new ProjectionBindingResolver([], Mock.Of<ILogger<ProjectionBindingResolver>>()),
            NullLogger<ProjectionProgramRunnerService>.Instance,
            new LaserGameStatusStore(),
            new ShowConversionService(_systemFactory.Object, new ShowLocks(), _events, NullLogger<ShowConversionService>.Instance),
            _events)
        {
            OrphanGrace = orphanGrace ?? TimeSpan.FromSeconds(60),
            RestartGrace = restartGrace ?? TimeSpan.FromMinutes(3),
        };

    private static ShowScene TextScene(string text, int durationMs = 60000, SceneAdvanceKind advance = SceneAdvanceKind.AfterTime) => new()
    {
        Layout = SceneLayout.Full,
        DurationMilliseconds = durationMs,
        AdvanceKind = advance,
        IsActive = true,
        Layers = [new ShowSceneLayer { Slot = 0, Kind = SceneLayerKind.Text, IsActive = true, SettingsJson = SceneLayerSettingsJson.Serialize(new TextLayerSettings { Text = text }) }],
    };

    private async Task<(Guid ClientId, Guid ShowId)> SeedPublishedShowAsync(params ShowScene[] scenes)
    {
        Guid clientId = Guid.NewGuid();

        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.Clients.Add(new Client { Id = clientId, CompanyId = 0, Name = "Kiosk" });
            await ctx.SaveChangesAsync();
        }

        Result<ProjectionProgram> show = await _shows.CreateShowAsync("Lobby", null);
        Assert.IsTrue((await _shows.SaveDraftAsync(show.Data!.Id, scenes)).IsSuccess);
        Assert.IsTrue((await _shows.PublishAsync(show.Data.Id, null)).IsSuccess);

        return (clientId, show.Data.Id);
    }

    private static string TextOf(ShowScene? scene) =>
        SceneLayerSettingsJson.Deserialize<TextLayerSettings>(scene!.Layers.Single().SettingsJson).Text;

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        DateTime until = DateTime.UtcNow.AddMilliseconds(timeoutMs);

        while (DateTime.UtcNow < until)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(20);
        }

        return condition();
    }

    [TestMethod]
    public async Task StartAgainForTheSameShow_RejoinsTheRunWhereItIs()
    {
        (Guid clientId, Guid showId) = await SeedPublishedShowAsync(TextScene("A"), TextScene("B"));
        ProjectionProgramRunnerService runner = CreateRunner();

        Result<Guid> first = await runner.StartAsync(clientId, 0, showId, true, 0, false);
        Assert.IsTrue(await WaitUntilAsync(() => runner.GetRunningState(clientId, 0)?.StepSequence > 0));
        runner.SkipToNextStep(clientId, 0);
        Assert.IsTrue(await WaitUntilAsync(() => runner.GetRunningState(clientId, 0)?.CurrentStepIndex == 1));

        // A reloaded page asks again.
        Result<Guid> second = await runner.StartAsync(clientId, 0, showId, true, 0, false);

        Assert.AreEqual(first.Data, second.Data, "the same run, not a new one");
        Assert.AreEqual(1, runner.GetRunningState(clientId, 0)!.CurrentStepIndex, "still on the scene it had reached");

        runner.Stop(clientId, 0);
    }

    [TestMethod]
    public async Task StartingATriggeredCopyOfAnAmbientShow_ReplacesItRatherThanJoining()
    {
        (Guid clientId, Guid showId) = await SeedPublishedShowAsync(TextScene("A"));
        ProjectionProgramRunnerService runner = CreateRunner();

        Result<Guid> ambient = await runner.StartAsync(clientId, 0, showId, true, 0, false);
        Result<Guid> triggered = await runner.StartAsync(clientId, 0, showId, false, 0, true);

        Assert.AreNotEqual(ambient.Data, triggered.Data);
        Assert.IsTrue(runner.GetRunningState(clientId, 0)!.IsTemporaryTrigger);

        runner.Stop(clientId, 0);
    }

    [TestMethod]
    public async Task ARunWithNoPageLeft_StopsAfterTheGracePeriod_UnlessOneComesBack()
    {
        (Guid clientId, Guid showId) = await SeedPublishedShowAsync(TextScene("A"));
        ProjectionProgramRunnerService runner = CreateRunner(TimeSpan.FromMilliseconds(300));

        Guid runId = (await runner.StartAsync(clientId, 0, showId, true, 0, false)).Data;

        runner.Release(clientId, 0, runId);
        await Task.Delay(100);

        // Came back in time: keeps going.
        Assert.AreEqual(runId, (await runner.StartAsync(clientId, 0, showId, true, 0, false)).Data);
        await Task.Delay(500);
        Assert.IsNotNull(runner.GetRunningState(clientId, 0), "a page rejoined, so the grace period's stop was called off");

        runner.Release(clientId, 0, runId);

        Assert.IsTrue(await WaitUntilAsync(() => runner.GetRunningState(clientId, 0) is null, 3000), "nobody came back");
    }

    [TestMethod]
    public async Task TwoPagesOnOneRun_ItKeepsGoingUntilBothHaveGone()
    {
        (Guid clientId, Guid showId) = await SeedPublishedShowAsync(TextScene("A"));
        ProjectionProgramRunnerService runner = CreateRunner(TimeSpan.FromMilliseconds(100));

        Guid runId = (await runner.StartAsync(clientId, 0, showId, true, 0, false)).Data;
        await runner.StartAsync(clientId, 0, showId, true, 0, false);

        runner.Release(clientId, 0, runId);
        await Task.Delay(400);
        Assert.IsNotNull(runner.GetRunningState(clientId, 0));

        runner.Release(clientId, 0, runId);
        Assert.IsTrue(await WaitUntilAsync(() => runner.GetRunningState(clientId, 0) is null, 3000));
    }

    [TestMethod]
    public async Task Publishing_SwapsTheNewRevisionInAtTheNextSceneBoundary()
    {
        (Guid clientId, Guid showId) = await SeedPublishedShowAsync(TextScene("Old A", 400), TextScene("Old B", 400));
        ProjectionProgramRunnerService runner = CreateRunner();

        await runner.StartAsync(clientId, 0, showId, true, 0, false);
        Assert.IsTrue(await WaitUntilAsync(() => runner.GetRunningState(clientId, 0)?.StepSequence > 0));
        int revision = runner.GetRunningState(clientId, 0)!.RevisionNumber;

        Assert.IsTrue((await _shows.SaveDraftAsync(showId, [TextScene("New only", 60000)])).IsSuccess);
        Assert.IsTrue((await _shows.PublishAsync(showId, null)).IsSuccess);

        Assert.IsTrue(await WaitUntilAsync(() => TextOf(runner.GetRunningState(clientId, 0)?.CurrentScene) == "New only"));

        ProjectionRunState state = runner.GetRunningState(clientId, 0)!;
        Assert.AreEqual(0, state.CurrentStepIndex, "a new revision starts from its first scene");
        Assert.HasCount(1, state.Scenes);
        Assert.IsTrue(state.RevisionNumber > revision);

        runner.Stop(clientId, 0);
    }

    [TestMethod]
    public async Task AManualScene_StaysUntilSkipped()
    {
        (Guid clientId, Guid showId) = await SeedPublishedShowAsync(TextScene("Wait for me", 100, SceneAdvanceKind.Manual), TextScene("Next"));
        ProjectionProgramRunnerService runner = CreateRunner();

        await runner.StartAsync(clientId, 0, showId, true, 0, false);
        Assert.IsTrue(await WaitUntilAsync(() => runner.GetRunningState(clientId, 0)?.StepSequence > 0));

        await Task.Delay(500);
        Assert.AreEqual(0, runner.GetRunningState(clientId, 0)!.CurrentStepIndex, "its duration doesn't move it on");

        runner.SkipToNextStep(clientId, 0);
        Assert.IsTrue(await WaitUntilAsync(() => runner.GetRunningState(clientId, 0)?.CurrentStepIndex == 1));

        runner.Stop(clientId, 0);
    }

    [TestMethod]
    public async Task AListenerThatThrows_DoesntEndTheShowOrStopOthersHearing()
    {
        (Guid clientId, Guid showId) = await SeedPublishedShowAsync(TextScene("A", 200), TextScene("B", 200));
        ProjectionProgramRunnerService runner = CreateRunner();

        int heard = 0;
        runner.OnProgramStepAdvanced += (_, _, _) => throw new InvalidOperationException("a broken page");
        runner.OnProgramStepAdvanced += (_, _, _) => Interlocked.Increment(ref heard);

        await runner.StartAsync(clientId, 0, showId, true, 0, false);

        Assert.IsTrue(await WaitUntilAsync(() => heard >= 3), "the show kept going past the throwing listener");
        Assert.IsNotNull(runner.GetRunningState(clientId, 0));

        runner.Stop(clientId, 0);
    }

    [TestMethod]
    public async Task AShowThatWasNeverPublished_DoesntStart()
    {
        Guid clientId = Guid.NewGuid();

        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.Clients.Add(new Client { Id = clientId, CompanyId = 0, Name = "Kiosk" });
            await ctx.SaveChangesAsync();
        }

        Result<ProjectionProgram> show = await _shows.CreateShowAsync("Draft only", null);
        await _shows.SaveDraftAsync(show.Data!.Id, [TextScene("Not yet")]);

        Result<Guid> started = await CreateRunner().StartAsync(clientId, 0, show.Data.Id, true, 0, false);

        Assert.IsFalse(started.IsSuccess);
        Assert.AreEqual("This show hasn't been published yet.", started.Error);
    }

    [TestMethod]
    public async Task State_SaysWhatComesNext_ForPreloading()
    {
        (Guid clientId, Guid showId) = await SeedPublishedShowAsync(TextScene("A"), TextScene("B"));
        ProjectionProgramRunnerService runner = CreateRunner();

        // Plays once: after B there's nothing.
        await runner.StartAsync(clientId, 0, showId, false, 0, false);
        Assert.IsTrue(await WaitUntilAsync(() => runner.GetRunningState(clientId, 0)?.StepSequence > 0));
        Assert.AreEqual(1, runner.GetRunningState(clientId, 0)!.NextStepIndex);

        runner.SkipToNextStep(clientId, 0);
        Assert.IsTrue(await WaitUntilAsync(() => runner.GetRunningState(clientId, 0)?.CurrentStepIndex == 1));
        Assert.IsNull(runner.GetRunningState(clientId, 0)!.NextStepIndex);

        runner.Stop(clientId, 0);
    }

    [TestMethod]
    public async Task ScenePlayed_CountsUpAndStopsWhilePaused()
    {
        (Guid clientId, Guid showId) = await SeedPublishedShowAsync(TextScene("A"));
        ProjectionProgramRunnerService runner = CreateRunner();

        await runner.StartAsync(clientId, 0, showId, true, 0, false);
        Assert.IsTrue(await WaitUntilAsync(() => runner.GetRunningState(clientId, 0)?.ScenePlayed > TimeSpan.FromMilliseconds(200)));

        runner.Pause(clientId, 0);
        TimeSpan paused = runner.GetRunningState(clientId, 0)!.ScenePlayed;
        await Task.Delay(300);
        Assert.AreEqual(paused, runner.GetRunningState(clientId, 0)!.ScenePlayed);

        runner.Stop(clientId, 0);
    }

    [TestMethod]
    public async Task TriggeringAShowAgain_StartsItFromTheTop()
    {
        (Guid clientId, Guid showId) = await SeedPublishedShowAsync(TextScene("A"), TextScene("B"));
        ProjectionProgramRunnerService runner = CreateRunner();

        Guid first = (await runner.StartAsync(clientId, 0, showId, false, 0, true)).Data;
        Assert.IsTrue(await WaitUntilAsync(() => runner.GetRunningState(clientId, 0)?.StepSequence > 0));
        runner.SkipToNextStep(clientId, 0);
        Assert.IsTrue(await WaitUntilAsync(() => runner.GetRunningState(clientId, 0)?.CurrentStepIndex == 1));

        Guid second = (await runner.StartAsync(clientId, 0, showId, false, 0, true)).Data;

        Assert.AreNotEqual(first, second);
        Assert.IsTrue(await WaitUntilAsync(() => runner.GetRunningState(clientId, 0) is { RunId: var id, CurrentStepIndex: 0, StepSequence: > 0 } && id == second));

        runner.Stop(clientId, 0);
    }

    private static List<ShowSceneShown> Listen(ProjectionProgramRunnerService runner, List<Guid>? ended = null)
    {
        List<ShowSceneShown> shown = [];
        runner.OnSceneShown += s => { lock (shown) { shown.Add(s); } };
        runner.OnRunEnded += id => { lock (shown) { ended?.Add(id); } };
        return shown;
    }

    [TestMethod]
    public async Task SceneShown_SaysHowEachSceneCameOn_ThenThatTheRunEnded()
    {
        (Guid clientId, Guid showId) = await SeedPublishedShowAsync(TextScene("A"), TextScene("B", 200));
        ProjectionProgramRunnerService runner = CreateRunner(restartGrace: TimeSpan.Zero);
        List<Guid> ended = [];
        List<ShowSceneShown> shown = Listen(runner, ended);

        Guid runId = (await runner.StartAsync(clientId, 0, showId, true, 0, false)).Data;
        Assert.IsTrue(await WaitUntilAsync(() => shown.Count == 1));
        runner.SkipToNextStep(clientId, 0);
        Assert.IsTrue(await WaitUntilAsync(() => shown.Count >= 3));
        runner.Stop(clientId, 0);
        Assert.IsTrue(await WaitUntilAsync(() => ended.Count == 1));

        CollectionAssert.AreEqual(new[] { SceneStart.Reached, SceneStart.Asked, SceneStart.Reached }, shown.Take(3).Select(s => s.Start).ToArray());
        CollectionAssert.AreEqual(new[] { 0, 1, 0 }, shown.Take(3).Select(s => s.SceneIndex).ToArray());
        CollectionAssert.AreEqual(new[] { false, false, true }, shown.Take(3).Select(s => s.HasLooped).ToArray());
        Assert.IsNull(shown[0].Previous);
        Assert.AreEqual(shown[0].Scene!.Id, shown[1].Previous!.Id);
        Assert.IsTrue(shown.All(s => s.WithCues && s.RunId == runId));
        Assert.AreEqual(runId, ended.Single());
    }

    [TestMethod]
    public async Task SceneShown_JustAfterTheServerStarted_IsPickedUp_ButATriggeredShowIsNot()
    {
        (Guid clientId, Guid showId) = await SeedPublishedShowAsync(TextScene("A"));
        ProjectionProgramRunnerService runner = CreateRunner();
        List<ShowSceneShown> shown = Listen(runner);

        await runner.StartAsync(clientId, 0, showId, true, 0, false);
        Assert.IsTrue(await WaitUntilAsync(() => shown.Count == 1));

        runner.ExpectTrigger(clientId, 1, showId, ShowTriggerRepeat.LoopUntilStopped, ShowTriggerPriority.Normal);
        await runner.StartAsync(clientId, 1, showId, false, 0, true);
        Assert.IsTrue(await WaitUntilAsync(() => shown.Count == 2));

        CollectionAssert.AreEqual(new[] { SceneStart.PickedUp, SceneStart.Reached }, shown.Select(s => s.Start).ToArray());

        runner.Stop(clientId, 0);
        runner.Stop(clientId, 1);
    }

    [TestMethod]
    [DataRow(false, null, true)]
    [DataRow(false, false, false)]
    [DataRow(true, null, false)]
    [DataRow(true, true, true)]
    public async Task ATriggeredShow_SetsOffItsCues_UnlessItsADraftOrAskedNotTo(bool draft, bool? asked, bool expected)
    {
        (Guid clientId, Guid showId) = await SeedPublishedShowAsync(TextScene("A"));
        ProjectionProgramRunnerService runner = CreateRunner();
        List<ShowSceneShown> shown = Listen(runner);

        runner.ExpectTrigger(clientId, 0, showId, ShowTriggerRepeat.LoopUntilStopped, ShowTriggerPriority.Normal, draft, asked);
        await runner.StartAsync(clientId, 0, showId, false, 0, true);

        Assert.IsTrue(await WaitUntilAsync(() => shown.Count == 1));
        Assert.AreEqual(expected, shown[0].WithCues);

        runner.Stop(clientId, 0);
    }

    [TestMethod]
    public async Task ATriggeredShowsPageGoing_StopsItStraightAway()
    {
        (Guid clientId, Guid showId) = await SeedPublishedShowAsync(TextScene("A"));
        ProjectionProgramRunnerService runner = CreateRunner(TimeSpan.FromMinutes(5));

        Guid runId = (await runner.StartAsync(clientId, 0, showId, false, 0, true)).Data;
        runner.Release(clientId, 0, runId);

        Assert.IsTrue(await WaitUntilAsync(() => runner.GetRunningState(clientId, 0) is null, 2000));
    }

    [TestMethod]
    public async Task PublishingDuringTheLastSceneOfAShowThatPlaysOnce_LetsItFinish()
    {
        (Guid clientId, Guid showId) = await SeedPublishedShowAsync(TextScene("Only", 600));
        ProjectionProgramRunnerService runner = CreateRunner();

        bool completed = false;
        runner.OnProgramCompletedNaturally += (_, _, _) => completed = true;

        await runner.StartAsync(clientId, 0, showId, false, 0, true);
        Assert.IsTrue(await WaitUntilAsync(() => runner.GetRunningState(clientId, 0)?.StepSequence > 0));

        Assert.IsTrue((await _shows.SaveDraftAsync(showId, [TextScene("New", 60000)])).IsSuccess);
        Assert.IsTrue((await _shows.PublishAsync(showId, null)).IsSuccess);

        Assert.IsTrue(await WaitUntilAsync(() => completed, 3000), "finished as it would have, rather than playing the new revision again");
    }

    [TestMethod]
    public async Task AHeldCopyOfAVideoScene_CountsTheVideosTimeFromTheFirstScene()
    {
        Guid file = Guid.NewGuid();

        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.FileMetadata.Add(new FileMetadata { Id = file, CompanyId = 0, FileName = "a.mp4", FilePath = "a.mp4", ContentType = "video/mp4", IsActive = true });
            await ctx.SaveChangesAsync();
        }

        ShowScene video = new() { Layout = SceneLayout.Full, BackgroundKind = SceneBackgroundKind.Video, BackgroundFileId = file, DurationMilliseconds = 400, IsActive = true };
        ShowScene held = new() { Layout = SceneLayout.Full, BackgroundKind = SceneBackgroundKind.Video, BackgroundFileId = file, ContinuePreviousBackground = true, DurationMilliseconds = 60000, IsActive = true };

        (Guid clientId, Guid showId) = await SeedPublishedShowAsync(video, held);
        ProjectionProgramRunnerService runner = CreateRunner();

        await runner.StartAsync(clientId, 0, showId, true, 0, false);
        Assert.IsTrue(await WaitUntilAsync(() => runner.GetRunningState(clientId, 0)?.CurrentStepIndex == 1));
        await Task.Delay(100);

        ProjectionRunState state = runner.GetRunningState(clientId, 0)!;
        Assert.IsTrue(state.BackgroundPlayed >= state.ScenePlayed + TimeSpan.FromMilliseconds(350), $"background {state.BackgroundPlayed}, scene {state.ScenePlayed}");

        runner.Stop(clientId, 0);
    }
}
