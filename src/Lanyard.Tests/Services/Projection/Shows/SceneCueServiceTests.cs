using System.Collections.Immutable;
using System.Text.Json;
using Lanyard.Application.Services;
using Lanyard.Application.Services.AudioClips;
using Lanyard.Application.Services.Clients;
using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Infrastructure.Models.Dmx;
using Lanyard.Shared.Projection.Shows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using NAudio.Wave;

namespace Lanyard.Tests.Services.Projection.Shows;

/// <summary>Which cues a show sets off as its scenes come on, and what's said when one doesn't happen.</summary>
[TestClass]
public class SceneCueServiceTests
{
    private const int Company = 3;

    private readonly Guid _screen = Guid.NewGuid();
    private readonly Guid _arena = Guid.NewGuid();
    private readonly Guid _elsewhere = Guid.NewGuid();
    private readonly Guid _show = Guid.NewGuid();
    private readonly Guid _lightsScene = Guid.NewGuid();
    private readonly Guid _clip = Guid.NewGuid();
    private readonly Guid _playlist = Guid.NewGuid();
    private readonly Guid _otherPlaylist = Guid.NewGuid();

    private readonly List<ActionRequest> _ran = [];
    private readonly HashSet<string> _offline = [];
    private Result<bool> _answer = Result<bool>.Ok(true);

    // What the kiosk says it's playing.
    private Guid? _loaded;
    private PlaybackState _state = PlaybackState.Stopped;

    private DbContextOptions<ApplicationDbContext> _options = null!;
    private Mock<IProjectionProgramRunnerService> _runner = null!;
    private Mock<ISceneCueLights> _lights = null!;
    private Mock<IKioskEventLog> _events = null!;
    private Mock<IAudioClipPlaybackService> _playback = null!;
    private ShowPublishEvents _published = null!;
    private SceneCueService _service = null!;
    private long _order;

    [TestInitialize]
    public async Task Setup()
    {
        _options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.Clients.Add(new Client { Id = _screen, CompanyId = Company, Name = "Lobby", LocationId = 1, MostRecentConnectionId = "lobby" });
            ctx.Clients.Add(new Client { Id = _arena, CompanyId = Company, Name = "Arena", LocationId = 1, MostRecentConnectionId = "arena" });
            ctx.Clients.Add(new Client { Id = _elsewhere, CompanyId = Company, Name = "Norwich", LocationId = 2, MostRecentConnectionId = "norwich" });
            ctx.DmxScenes.Add(new DmxScene { Id = _lightsScene, CompanyId = Company, ClientId = _arena, Name = "Red wash", IsActive = true, CreateByUserId = "user", Steps = [new DmxSceneStep { Name = "Step 1", StepNumber = 1, CreateByUserId = "user" }] });
            ctx.AudioClips.Add(new AudioClip { Id = _clip, CompanyId = Company, Name = "Horn" });
            ctx.Playlists.Add(new Playlist { Id = _playlist, CompanyId = Company, Name = "Party", CreateByUserId = "user" });
            ctx.Playlists.Add(new Playlist { Id = _otherPlaylist, CompanyId = Company, Name = "Calm", CreateByUserId = "user" });
            await ctx.SaveChangesAsync();
        }

        Mock<ISystemDbContextFactory> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(_options));

        Mock<IActionRunner> actions = new();
        actions.Setup(a => a.RunAsync(It.IsAny<ActionRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync((ActionRequest request, CancellationToken _) =>
        {
            lock (_ran)
            {
                _ran.Add(request);
            }

            // As the kiosk would report a moment later.
            if (_answer.IsSuccess && request.ActionType == AutomationActionTypes.MusicControl)
            {
                JsonElement settings = JsonDocument.Parse(request.ParametersJson).RootElement;
                bool plays = settings.GetProperty("Operation").GetString() == "Play";
                _state = plays ? PlaybackState.Playing : PlaybackState.Paused;
                _loaded = plays ? settings.GetProperty("PlaylistId").GetGuid() : _loaded;
            }

            return _answer;
        });

        Mock<IMusicPlayerService> music = new();
        music.Setup(m => m.GetCurrentPlaybackState(It.IsAny<Guid>())).Returns(() => _state);
        music.Setup(m => m.GetCurrentPlaylist(It.IsAny<Guid>())).Returns(() => _loaded is Guid id ? new Playlist { Id = id, Name = "Loaded", CreateByUserId = "user" } : null);
        music.Setup(m => m.IsPlaylistLoaded(It.IsAny<Guid>(), It.IsAny<Guid>())).Returns((Guid _, Guid id) => _loaded == id && _state != PlaybackState.Stopped);

        _runner = new();
        _lights = new();
        _lights.Setup(l => l.FireAsync(It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<SceneCue>>(), It.IsAny<IReadOnlyList<SceneCue>>()))
            .ReturnsAsync(ImmutableDictionary<Guid, string>.Empty);
        _events = new();
        _playback = new();
        _published = new(NullLogger<ShowPublishEvents>.Instance);

        _service = new SceneCueService(
            _runner.Object, actions.Object, _lights.Object, music.Object, _playback.Object, _published, _events.Object, factory.Object, NullLogger<SceneCueService>.Instance)
        {
            ConnectWait = TimeSpan.Zero,
            MusicReportWait = TimeSpan.FromMilliseconds(300),
            IsConnected = connection => connection is not null && !_offline.Contains(connection),
        };

        await _service.StartAsync(CancellationToken.None);
    }

    [TestCleanup]
    public Task Cleanup() => _service.StopAsync(CancellationToken.None);

    private SceneCue Lights(SceneCueLightsRun run = SceneCueLightsRun.UntilNextCue) =>
        new() { Id = Guid.NewGuid(), Kind = SceneCueKind.Lights, KioskId = _arena, ItemId = _lightsScene, LightsRun = run };

    private SceneCue Clip(Guid? kiosk = null) => new() { Id = Guid.NewGuid(), Kind = SceneCueKind.Clip, KioskId = kiosk, ItemId = _clip };

    private SceneCue Music(Guid playlist) => new() { Id = Guid.NewGuid(), Kind = SceneCueKind.Music, ItemId = playlist };

    private static ShowScene Scene(params SceneCue[] cues) => new() { Id = Guid.NewGuid(), CuesJson = SceneCues.Serialize(cues) };

    /// <summary>One playing of a show on a screen, moved along by hand.</summary>
    private sealed record Playing(Guid RunId, long Order, Guid Screen, int Display, IReadOnlyList<ShowScene> Scenes, bool WithCues)
    {
        public ShowScene? Previous;
        public IReadOnlyList<int> Before = [];
    }

    private Playing Play(IReadOnlyList<ShowScene> scenes, Guid? screen = null, int display = 0, bool withCues = true) =>
        new(Guid.NewGuid(), ++_order, screen ?? _screen, display, scenes, withCues);

    private Task ShowAsync(Playing run, int index, SceneStart start = SceneStart.Reached, Guid? show = null)
    {
        ShowSceneShown shown = new(run.RunId, run.Order, run.Screen, run.Display, show ?? _show, "Welcome", Company, 1, run.Scenes, index, run.Previous, start, run.Before, run.WithCues);
        (run.Previous, run.Before) = (shown.Scene, []);
        _runner.Raise(r => r.OnSceneShown += null, shown);
        return _service.WhenIdleAsync();
    }

    private Task EndAsync(Playing run)
    {
        _runner.Raise(r => r.OnRunEnded += null, run.RunId);
        return _service.WhenIdleAsync();
    }

    private List<string> MusicDone() => [.. _ran.Where(r => r.ActionType == AutomationActionTypes.MusicControl)
        .Select(r => JsonDocument.Parse(r.ParametersJson).RootElement.GetProperty("Operation").GetString()!)];

    [TestMethod]
    public async Task ASceneComingOn_SetsOffEachOfItsCues()
    {
        SceneCue lights = Lights();
        Playing run = Play([Scene(lights, Clip(), Music(_playlist))]);

        await ShowAsync(run, 0);

        _lights.Verify(l => l.FireAsync(_arena, run.RunId, Company, It.Is<IReadOnlyList<SceneCue>>(c => c.Single() == lights), It.IsAny<IReadOnlyList<SceneCue>>()), Times.Once);

        ActionRequest clip = _ran.Single(r => r.ActionType == AutomationActionTypes.PlayAudioClip);
        Assert.AreEqual(AudioClipPlaySource.Show, clip.ClipSource);
        Assert.AreEqual(Company, clip.CompanyId);
        Assert.AreEqual(_screen, JsonDocument.Parse(clip.ParametersJson).RootElement.GetProperty("TargetClientId").GetGuid(), "no kiosk chosen means the one showing the scene");
        CollectionAssert.AreEqual(new[] { "Play" }, MusicDone());
        Assert.AreEqual(0, _service.GetProblems(_screen, 0).Count);
    }

    [TestMethod]
    public async Task AShowPlayedWithoutItsCues_SetsNothingOff()
    {
        Playing run = Play([Scene(Lights(), Clip(), Music(_playlist))], withCues: false);

        await ShowAsync(run, 0);
        await EndAsync(run);

        Assert.AreEqual(0, _ran.Count);
        _lights.VerifyNoOtherCalls();
    }

    // What Ben asked for: the music carries on however many times the show goes round.
    [TestMethod]
    public async Task ALoopingShow_StartsItsMusicOnce()
    {
        Playing run = Play([Scene(Music(_playlist)), Scene()]);

        for (int round = 0; round < 4; round++)
        {
            await ShowAsync(run, 0);
            await ShowAsync(run, 1);
        }

        CollectionAssert.AreEqual(new[] { "Play" }, MusicDone());
    }

    [TestMethod]
    public async Task MusicCue_AnotherPlaylistPlaying_SwitchesToIt()
    {
        (_loaded, _state) = (_otherPlaylist, PlaybackState.Playing);

        await ShowAsync(Play([Scene(Music(_playlist))]), 0);

        CollectionAssert.AreEqual(new[] { "Play" }, MusicDone());
        Assert.AreEqual(_playlist, _loaded);
    }

    [TestMethod]
    [DataRow(PlaybackState.Paused)]
    [DataRow(PlaybackState.Stopped)]
    public async Task MusicCue_ItsPlaylistNotPlaying_StartsItWhereItWas(PlaybackState state)
    {
        (_loaded, _state) = (_playlist, state);

        await ShowAsync(Play([Scene(Music(_playlist))]), 0);

        CollectionAssert.AreEqual(new[] { "Play" }, MusicDone());
        Assert.IsTrue(JsonDocument.Parse(_ran.Single().ParametersJson).RootElement.GetProperty("ResumeIfLoaded").GetBoolean());
    }

    [TestMethod]
    public async Task MusicCue_KioskSlowToSayItStarted_IsNotStartedAgain()
    {
        Playing run = Play([Scene(Music(_playlist)), Scene()]);
        await ShowAsync(run, 0);
        _state = PlaybackState.Stopped;
        await ShowAsync(run, 1);

        Task again = ShowAsync(run, 0);
        await Task.Delay(100);
        _state = PlaybackState.Playing;
        await again;

        CollectionAssert.AreEqual(new[] { "Play" }, MusicDone());
    }

    [TestMethod]
    public async Task PauseCue_PausesOnlyWhatIsPlaying()
    {
        SceneCue pause = new() { Id = Guid.NewGuid(), Kind = SceneCueKind.Music, PausesMusic = true };
        (_loaded, _state) = (_playlist, PlaybackState.Playing);
        Playing run = Play([Scene(pause), Scene()]);

        await ShowAsync(run, 0);
        await ShowAsync(run, 1);
        await ShowAsync(run, 0);

        CollectionAssert.AreEqual(new[] { "Pause" }, MusicDone());
    }

    [TestMethod]
    public async Task PickingAShowBackUp_PutsTheLightsBack_WithoutTheSounds()
    {
        SceneCue earlier = Lights();
        Playing run = Play([Scene(earlier), Scene(Clip(), Music(_playlist))]);
        run.Before = [0];

        await ShowAsync(run, 1, SceneStart.PickedUp);

        _lights.Verify(l => l.FireAsync(_arena, run.RunId, Company, It.Is<IReadOnlyList<SceneCue>>(c => c.Single() == earlier), It.IsAny<IReadOnlyList<SceneCue>>()), Times.Once);
        Assert.AreEqual(0, _ran.Count);
    }

    [TestMethod]
    public async Task AKioskAtAnotherLocation_IsLeftAlone_AndSaysWhy()
    {
        await ShowAsync(Play([Scene(Clip(_elsewhere), Lights())]), 0);

        Assert.AreEqual(0, _ran.Count);
        SceneCueProblem problem = _service.GetProblems(_screen, 0).Single();
        StringAssert.StartsWith(problem.Text, "Audio clip cue “Horn” didn't run at ");
        StringAssert.EndsWith(problem.Text, ": Norwich is at another location");
    }

    [TestMethod]
    public async Task AKioskAtAnotherLocation_IsNoProblem_WhenTheSceneHasACueForThisOneToo()
    {
        SceneCue lightsElsewhere = Lights() with { Id = Guid.NewGuid(), KioskId = _elsewhere };

        await ShowAsync(Play([Scene(Clip(_elsewhere), Clip(_arena), lightsElsewhere, Lights())]), 0);

        Assert.AreEqual(1, _ran.Count);
        Assert.AreEqual(0, _service.GetProblems(_screen, 0).Count);
    }

    [TestMethod]
    public async Task OneShowOnTwoScreens_SetsAKiosksCuesOffOnce()
    {
        ShowScene[] scenes = [Scene(Clip(_arena)), Scene()];
        Playing first = Play(scenes);
        Playing second = Play(scenes, display: 1);

        await ShowAsync(first, 0);
        await ShowAsync(second, 0);
        Assert.AreEqual(1, _ran.Count);

        await EndAsync(first);
        await ShowAsync(second, 1);
        await ShowAsync(second, 0);
        Assert.AreEqual(2, _ran.Count, "the other screen takes over");
    }

    [TestMethod]
    public async Task TheShowEnding_TellsTheLightsItChanged()
    {
        Playing run = Play([Scene(Lights()), Scene()]);

        await ShowAsync(run, 0);
        await ShowAsync(run, 1);
        _lights.Verify(l => l.SceneEndedAsync(_arena, run.RunId), Times.Once);

        await EndAsync(run);
        _lights.Verify(l => l.RunEndedAsync(_arena, run.RunId), Times.Once);
    }

    [TestMethod]
    public async Task AnOfflineKiosk_IsAProblemOnce_UntilTheCueWorks()
    {
        SceneCue clip = Clip(_arena);
        Playing run = Play([Scene(clip), Scene()]);
        int changes = 0;
        _service.OnProblemsChanged += (_, _) => changes++;
        _offline.Add("arena");

        await ShowAsync(run, 0);
        SceneCueProblem problem = _service.GetProblems(_screen, 0).Single();
        StringAssert.StartsWith(problem.Text, "Audio clip cue “Horn” didn't run at ");
        StringAssert.EndsWith(problem.Text, "Arena is offline");
        Assert.AreEqual(1, changes);

        await ShowAsync(run, 1);
        await ShowAsync(run, 0);
        Assert.AreEqual(1, _service.GetProblems(_screen, 0).Count);
        _events.Verify(e => e.CueFailed(_screen, 0, _show), Times.Once, "a looping show mustn't fill the timeline");
        Assert.AreEqual(0, _ran.Count);

        _offline.Clear();
        await ShowAsync(run, 1);
        await ShowAsync(run, 0);
        Assert.AreEqual(0, _service.GetProblems(_screen, 0).Count);
        Assert.AreEqual(1, _ran.Count);
    }

    [TestMethod]
    public async Task SomethingDeletedOrRefused_IsAProblem_AndGoesWithTheShow()
    {
        SceneCue gone = Clip() with { ItemId = Guid.NewGuid() };
        _answer = Result<bool>.Fail("Audio clips are switched off here.");
        Playing run = Play([Scene(gone, Clip())]);

        await ShowAsync(run, 0);

        string[] problems = [.. _service.GetProblems(_screen, 0).Select(p => p.Text).Order()];
        Assert.AreEqual(2, problems.Length);
        Assert.IsTrue(problems.Any(p => p.EndsWith("the audio clip was deleted")));
        Assert.IsTrue(problems.Any(p => p.EndsWith("Audio clips are switched off here")));

        await EndAsync(run);
        Assert.AreEqual(0, _service.GetProblems(_screen, 0).Count);
    }

    [TestMethod]
    public async Task Test_RunsTheLightsForAFewSeconds_WhateverTheCueSays()
    {
        SceneCue lights = Lights();

        Assert.IsTrue((await _service.TestAsync(lights, _arena, Company)).IsSuccess);

        _lights.Verify(l => l.FireAsync(_arena, null, Company, It.Is<IReadOnlyList<SceneCue>>(c =>
            c.Single().LightsRun == SceneCueLightsRun.ForSeconds && c.Single().Seconds == SceneCueService.TestLightsSeconds), It.IsAny<IReadOnlyList<SceneCue>>()), Times.Once);

        _offline.Add("arena");
        Assert.AreEqual("Arena is offline.", (await _service.TestAsync(lights, _arena, Company)).Error);
        Assert.IsFalse((await _service.TestAsync(lights, _arena, Company + 1)).IsSuccess, "another company's kiosk");
    }

    [TestMethod]
    public async Task Publishing_SendsTheShowsClipsToItsKiosks()
    {
        TaskCompletionSource sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _playback.Setup(p => p.PrefetchClipsForKioskAsync(_arena)).Returns(Task.CompletedTask).Callback(() => sent.TrySetResult());

        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.ProjectionPrograms.Add(new ProjectionProgram
            {
                Id = _show, CompanyId = Company, Name = "Welcome", IsActive = true,
                Revisions = [new ShowRevision { State = ShowRevisionState.Published, RevisionNumber = 1, Scenes = [Scene(Clip(_arena))] }],
            });
            await ctx.SaveChangesAsync();
        }

        _published.RaisePublished(_show);

        await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private void VerifyFired(Playing run, SceneCue cue, SceneCue? under = null) =>
        _lights.Verify(l => l.FireAsync(_arena, run.RunId, Company, It.Is<IReadOnlyList<SceneCue>>(c => c.Single() == cue),
            It.Is<IReadOnlyList<SceneCue>>(u => u.SingleOrDefault() == under)), Times.Once);

    [TestMethod]
    public async Task PickingUpASceneWithItsOwnLights_KeepsTheEarlierOnesForAfterIt()
    {
        SceneCue earlier = Lights();
        SceneCue now = Lights(SceneCueLightsRun.UntilSceneEnds);
        Playing run = Play([Scene(earlier), Scene(now)]);
        run.Before = [0];

        await ShowAsync(run, 1, SceneStart.PickedUp);

        VerifyFired(run, now, under: earlier);
    }

    [TestMethod]
    public async Task TheScreenMovingToAnotherShow_EndsTheLastOnesLightsAndProblems()
    {
        Playing run = Play([Scene(Lights(), Clip() with { ItemId = Guid.NewGuid() })]);
        await ShowAsync(run, 0);
        Assert.AreEqual(1, _service.GetProblems(_screen, 0).Count);

        Playing next = run with { Scenes = [Scene()] };
        await ShowAsync(next, 0, show: Guid.NewGuid());

        _lights.Verify(l => l.RunEndedAsync(_arena, run.RunId), Times.Once);
        Assert.AreEqual(0, _service.GetProblems(_screen, 0).Count);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TheLeadingScreenGoing_LeavesTheShowsLightsWithTheOther(bool ends)
    {
        SceneCue lights = Lights();
        ShowScene[] scenes = [Scene(lights)];
        Playing first = Play(scenes);
        Playing second = Play(scenes, display: 1);
        await ShowAsync(first, 0);
        await ShowAsync(second, 0);

        if (ends)
        {
            await EndAsync(first);
        }
        else
        {
            await ShowAsync(first with { Scenes = [Scene()] }, 0, show: Guid.NewGuid());
        }

        // A show of one scene never reaches its cue again by itself.
        VerifyFired(second, lights);
    }

    [TestMethod]
    public async Task ADmxSceneWithNoSteps_IsAProblem_AndTheLightsArentTouched()
    {
        SceneCue lights = Lights() with { ItemId = Guid.NewGuid() };

        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.DmxScenes.Add(new DmxScene { Id = lights.ItemId.Value, CompanyId = Company, ClientId = _arena, Name = "New scene", IsActive = true, CreateByUserId = "user" });
            await ctx.SaveChangesAsync();
        }

        await ShowAsync(Play([Scene(lights)]), 0);

        StringAssert.EndsWith(_service.GetProblems(_screen, 0).Single().Text, "the DMX scene has no steps");
        _lights.Verify(l => l.FireAsync(It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<SceneCue>>(), It.IsAny<IReadOnlyList<SceneCue>>()), Times.Never);
    }
}
