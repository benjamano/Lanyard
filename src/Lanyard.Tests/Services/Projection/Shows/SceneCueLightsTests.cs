using System.Collections.Concurrent;
using System.Text.Json;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Infrastructure.Models.Dmx;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Projection.Shows;

/// <summary>
/// The lights a show changes, and how they go back. Uses the real DMX scene runner over a pretend
/// output, because what matters is the levels left on the channels.
/// </summary>
[TestClass]
public class SceneCueLightsTests
{
    private const int Company = 3;

    private readonly Guid _kiosk = Guid.NewGuid();
    private readonly Guid _run = Guid.NewGuid();
    private readonly ConcurrentDictionary<int, byte> _levels = new();
    private readonly ConcurrentDictionary<Guid, Dictionary<int, byte>> _overlays = new();
    private readonly List<Action<IReadOnlyList<DmxChannel>>> _watching = [];

    private DbContextOptions<ApplicationDbContext> _options = null!;
    private Mock<IDmxService> _dmx = null!;
    private DmxSceneRunnerService _scenes = null!;
    private SceneCueLights _lights = null!;

    [TestInitialize]
    public void Setup()
    {
        _options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

        Mock<ISystemDbContextFactory> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(_options));

        _dmx = new();
        _dmx.Setup(d => d.GetDmxChannelsAsync(_kiosk)).ReturnsAsync(() => Channels(Showing));
        _dmx.Setup(d => d.GetLevelsUnderneathAsync(_kiosk)).ReturnsAsync(() => Channels(c => _levels.GetValueOrDefault(c)));
        _dmx.Setup(d => d.UpdateChannelValuesAsync(_kiosk, It.IsAny<IReadOnlyList<DmxChannel>>())).Returns((Guid _, IReadOnlyList<DmxChannel> batch) =>
        {
            foreach (DmxChannel channel in batch)
            {
                _levels[channel.Address] = channel.Value;
            }

            return ChangedAsync(batch.Select(c => c.Address));
        });
        _dmx.Setup(d => d.SetOverlayAsync(_kiosk, It.IsAny<Guid>(), It.IsAny<IReadOnlyList<DmxChannel>>())).Returns((Guid _, Guid id, IReadOnlyList<DmxChannel> batch) =>
        {
            _overlays[id] = batch.ToDictionary(c => c.Address, c => c.Value);
            return Task.CompletedTask;
        });
        _dmx.Setup(d => d.RemoveOverlayAsync(_kiosk, It.IsAny<Guid>())).Returns((Guid _, Guid id) =>
        {
            _overlays.TryRemove(id, out Dictionary<int, byte>? _);
            return Task.CompletedTask;
        });
        _dmx.Setup(d => d.SubscribeToLevelsUnderneath(_kiosk, It.IsAny<Action<IReadOnlyList<DmxChannel>>>()))
            .Returns((Guid _, Action<IReadOnlyList<DmxChannel>> handler) =>
            {
                _watching.Add(handler);
                Mock<IDisposable> subscription = new();
                subscription.Setup(s => s.Dispose()).Callback(() => _watching.Remove(handler));
                return subscription.Object;
            });

        _scenes = new DmxSceneRunnerService(factory.Object, _dmx.Object, Mock.Of<IBeatClockService>(), NullLogger<DmxSceneRunnerService>.Instance);

        Mock<IActionRunner> actions = new();
        actions.Setup(a => a.RunAsync(It.IsAny<ActionRequest>(), It.IsAny<CancellationToken>())).Returns((ActionRequest request, CancellationToken _) =>
        {
            JsonElement settings = JsonDocument.Parse(request.ParametersJson).RootElement;
            JsonElement hold = settings.GetProperty("HoldMilliseconds");

            return _scenes.StartSceneAsync(
                settings.GetProperty("TargetClientId").GetGuid(), settings.GetProperty("SceneId").GetGuid(),
                hold.ValueKind == JsonValueKind.Null ? null : TimeSpan.FromMilliseconds(hold.GetInt32()));
        });

        _lights = new SceneCueLights(actions.Object, _dmx.Object, _scenes, factory.Object, NullLogger<SceneCueLights>.Instance);
    }

    /// <summary>A looping DMX scene that holds some channels at a level.</summary>
    private async Task<Guid> SceneAsync(byte level, params int[] channels) => await SceneAsync(level, false, channels);

    private async Task<Guid> SceneAsync(byte level, bool momentary, params int[] channels)
    {
        Guid id = Guid.NewGuid();

        await using ApplicationDbContext ctx = new(_options);
        ctx.DmxScenes.Add(new DmxScene { Id = id, CompanyId = Company, ClientId = _kiosk, Name = $"Scene {level}", IsActive = true, Loop = true, IsMomentary = momentary, CreateByUserId = "user" });
        ctx.DmxSceneSteps.Add(new DmxSceneStep
        {
            Id = Guid.NewGuid(), SceneId = id, StepNumber = 1, Name = "Step 1", Duration = TimeSpan.FromMilliseconds(50), CreateByUserId = "user",
            ChannelValues = [.. channels.Select(c => new DmxSceneStepChannelValue { Id = Guid.NewGuid(), ChannelNumber = c, Value = level, CreateByUserId = "user" })],
        });
        await ctx.SaveChangesAsync();

        return id;
    }

    private SceneCue Cue(Guid scene, SceneCueLightsRun run = SceneCueLightsRun.UntilNextCue, int seconds = 5) =>
        new() { Id = Guid.NewGuid(), Kind = SceneCueKind.Lights, KioskId = _kiosk, ItemId = scene, LightsRun = run, Seconds = seconds };

    private async Task FireAsync(params SceneCue[] cues)
    {
        IReadOnlyDictionary<Guid, string> problems = await _lights.FireAsync(_kiosk, _run, Company, cues, []);
        Assert.AreEqual(0, problems.Count, string.Join(", ", problems.Values));
    }

    // What a flash button shows is over the levels, not one of them.
    private byte Showing(int channel) =>
        _overlays.Values.FirstOrDefault(o => o.ContainsKey(channel)) is { } overlay ? overlay[channel] : _levels.GetValueOrDefault(channel);

    private static Result<IEnumerable<DmxChannel>> Channels(Func<int, byte> level) =>
        Result<IEnumerable<DmxChannel>>.Ok([.. Enumerable.Range(1, 8).Select(c => new DmxChannel { Address = c, Value = level(c) })]);

    private Task ChangedAsync(IEnumerable<int> channels)
    {
        List<DmxChannel> batch = [.. channels.Select(c => new DmxChannel { Address = c, Value = _levels.GetValueOrDefault(c) })];

        foreach (Action<IReadOnlyList<DmxChannel>> handler in _watching.ToArray())
        {
            handler(batch);
        }

        return Task.CompletedTask;
    }

    private Task OnTheDeskAsync(int channel, byte level) => _dmx.Object.UpdateChannelValuesAsync(_kiosk, [new DmxChannel { Address = channel, Value = level }]);

    private async Task LevelsBecomeAsync(params int[] expected)
    {
        DateTime until = DateTime.UtcNow.AddSeconds(5);
        int[] now;

        do
        {
            now = [.. Enumerable.Range(1, expected.Length).Select(c => (int)Showing(c))];

            if (now.SequenceEqual(expected))
            {
                return;
            }

            await Task.Delay(20);
        }
        while (DateTime.UtcNow < until);

        CollectionAssert.AreEqual(expected, now);
    }

    [TestMethod]
    public async Task TheShowEnding_PutsTheLightsBack()
    {
        Guid house = await SceneAsync(40, 1, 2);
        await _scenes.StartSceneAsync(_kiosk, house);
        await LevelsBecomeAsync(40, 40, 0);

        await FireAsync(Cue(await SceneAsync(200, 2, 3)));
        await LevelsBecomeAsync(40, 200, 200);
        Assert.IsFalse(_scenes.GetRunningSceneIds(_kiosk).Contains(house), "a cue takes the place of what was running");

        await _lights.RunEndedAsync(_kiosk, _run);

        await LevelsBecomeAsync(40, 40, 0);
        CollectionAssert.AreEqual(new[] { house }, _scenes.GetRunningSceneIds(_kiosk).ToArray());
        Assert.AreEqual(0, _watching.Count);
    }

    [TestMethod]
    public async Task SomebodyMovesAFaderDuringTheShow_TheirsStays()
    {
        await FireAsync(Cue(await SceneAsync(200, 1)));
        await LevelsBecomeAsync(200, 0);

        await OnTheDeskAsync(2, 90);
        await _lights.RunEndedAsync(_kiosk, _run);

        await LevelsBecomeAsync(200, 90);
        Assert.AreEqual(0, _scenes.GetRunningSceneIds(_kiosk).Count, "nothing of the show's keeps running");
    }

    [TestMethod]
    public async Task SomebodyStartsAnotherSceneDuringTheShow_TheirsStays()
    {
        Guid theirs = await SceneAsync(90, 2);
        await FireAsync(Cue(await SceneAsync(200, 1)));

        await _scenes.StartSceneAsync(_kiosk, theirs);
        await _lights.RunEndedAsync(_kiosk, _run);

        CollectionAssert.AreEqual(new[] { theirs }, _scenes.GetRunningSceneIds(_kiosk).ToArray());
        await LevelsBecomeAsync(200, 90);
    }

    [TestMethod]
    public async Task ALaterCueAfterSomebodyChangedTheLights_GoesBackToTheirs()
    {
        await FireAsync(Cue(await SceneAsync(200, 1)));
        await LevelsBecomeAsync(200, 0);
        await OnTheDeskAsync(2, 90);

        await FireAsync(Cue(await SceneAsync(120, 2)));
        await LevelsBecomeAsync(200, 120);
        await _lights.RunEndedAsync(_kiosk, _run);

        await LevelsBecomeAsync(200, 90);
    }

    [TestMethod]
    public async Task LightsForOneScene_GoBackToTheOnesTheShowHadSet()
    {
        Guid standing = await SceneAsync(100, 1);
        await FireAsync(Cue(standing));
        await LevelsBecomeAsync(100, 0);

        await FireAsync(Cue(await SceneAsync(255, 1, 2), SceneCueLightsRun.UntilSceneEnds));
        await LevelsBecomeAsync(255, 255);

        await _lights.SceneEndedAsync(_kiosk, _run);

        await LevelsBecomeAsync(100, 0);
        CollectionAssert.AreEqual(new[] { standing }, _scenes.GetRunningSceneIds(_kiosk).ToArray());
    }

    [TestMethod]
    public async Task LightsForASetTime_GoBackByThemselves()
    {
        _levels[1] = 30;

        await FireAsync(Cue(await SceneAsync(255, 1), SceneCueLightsRun.ForSeconds, 1));
        await LevelsBecomeAsync(255);

        await LevelsBecomeAsync(30);
        Assert.AreEqual(0, _scenes.GetRunningSceneIds(_kiosk).Count);
    }

    [TestMethod]
    public async Task TheSameLightsComingRoundAgain_CarryOn()
    {
        SceneCue cue = Cue(await SceneAsync(100, 1));
        int started = 0;
        _scenes.OnSceneStarted += (_, _) => started++;

        await FireAsync(cue);
        await FireAsync(cue);
        await FireAsync(cue);

        Assert.AreEqual(1, started);
    }

    [TestMethod]
    public async Task AnotherShowTakingOver_GoesBackToBeforeBoth()
    {
        _levels[1] = 30;
        Guid second = Guid.NewGuid();
        await FireAsync(Cue(await SceneAsync(100, 1)));
        await LevelsBecomeAsync(100);

        await _lights.FireAsync(_kiosk, second, Company, [Cue(await SceneAsync(200, 1))], []);
        await _lights.RunEndedAsync(_kiosk, _run);
        await LevelsBecomeAsync(200);

        await _lights.RunEndedAsync(_kiosk, second);
        await LevelsBecomeAsync(30);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(60)]
    public async Task AFlashHeldAsTheShowStarts_IsNotHowTheLightsWere(int underneath)
    {
        _levels[2] = (byte)underneath;
        Guid flash = await SceneAsync(255, true, 2);
        await _scenes.StartSceneAsync(_kiosk, flash);
        await LevelsBecomeAsync(0, 255);

        await FireAsync(Cue(await SceneAsync(100, 1, 2)));
        await LevelsBecomeAsync(100, 100);

        await _lights.RunEndedAsync(_kiosk, _run);

        await LevelsBecomeAsync(0, underneath);
        Assert.AreEqual(0, _scenes.GetRunningSceneIds(_kiosk).Count);
    }

    [TestMethod]
    public async Task TwoFlashesHeldAsTheShowStarts_AreNotHowTheLightsWere()
    {
        Guid house = await SceneAsync(40, 1, 2, 3);
        await _scenes.StartSceneAsync(_kiosk, house);
        await LevelsBecomeAsync(40, 40, 40);

        await _scenes.StartSceneAsync(_kiosk, await SceneAsync(255, true, 1, 2));
        await _scenes.StartSceneAsync(_kiosk, await SceneAsync(255, true, 2, 3));
        await LevelsBecomeAsync(255, 255, 255);

        await FireAsync(Cue(await SceneAsync(100, 1, 2, 3)));
        await LevelsBecomeAsync(100, 100, 100);

        await _lights.RunEndedAsync(_kiosk, _run);

        await LevelsBecomeAsync(40, 40, 40);
        CollectionAssert.AreEqual(new[] { house }, _scenes.GetRunningSceneIds(_kiosk).ToArray());
    }

    [TestMethod]
    public async Task ACueThatIsItselfAFlash_LeavesTheLightsFromBeforeTheShow()
    {
        _levels[1] = 30;
        Guid house = await SceneAsync(60, 2);
        await _scenes.StartSceneAsync(_kiosk, house);
        await LevelsBecomeAsync(30, 60);

        await FireAsync(Cue(await SceneAsync(255, true, 1, 2)));
        await LevelsBecomeAsync(255, 255);

        await _lights.RunEndedAsync(_kiosk, _run);

        await LevelsBecomeAsync(30, 60);
        CollectionAssert.AreEqual(new[] { house }, _scenes.GetRunningSceneIds(_kiosk).ToArray());
    }

    [TestMethod]
    public async Task AFlashPressedDuringTheShow_LeavesTheShowsLightsWhenItEnds()
    {
        Guid cue = await SceneAsync(100, 1, 2);
        await FireAsync(Cue(cue));
        await LevelsBecomeAsync(100, 100);

        Guid flash = await SceneAsync(255, true, 2);
        await _scenes.StartSceneAsync(_kiosk, flash);
        await LevelsBecomeAsync(100, 255);

        _scenes.StopScene(flash);

        await LevelsBecomeAsync(100, 100);
        CollectionAssert.AreEqual(new[] { cue }, _scenes.GetRunningSceneIds(_kiosk).ToArray());
    }

    private async Task<Guid> ShowOverTheHouseLightsAsync()
    {
        Guid house = await SceneAsync(40, 1, 2);
        await _scenes.StartSceneAsync(_kiosk, house);
        await LevelsBecomeAsync(40, 40, 0);
        await FireAsync(Cue(await SceneAsync(200, 1, 2)));
        await LevelsBecomeAsync(200, 200, 0);

        return house;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AFlashDuringTheShow_TheLightsStillGoBackWhenItEnds(bool pressedTwice)
    {
        Guid house = await ShowOverTheHouseLightsAsync();
        Guid flash = await SceneAsync(255, true, 2, 3);

        for (int press = 0; press < (pressedTwice ? 2 : 1); press++)
        {
            await _scenes.StartSceneAsync(_kiosk, flash);
        }

        await LevelsBecomeAsync(200, 255, 255);
        _scenes.StopScene(flash);
        await LevelsBecomeAsync(200, 200, 0);

        await _lights.RunEndedAsync(_kiosk, _run);

        await LevelsBecomeAsync(40, 40, 0);
        CollectionAssert.AreEqual(new[] { house }, _scenes.GetRunningSceneIds(_kiosk).ToArray());
    }

    [TestMethod]
    public async Task AFlashStillOnAsTheShowEnds_CarriesOnOverTheLightsFromBefore()
    {
        Guid house = await ShowOverTheHouseLightsAsync();
        Guid flash = await SceneAsync(255, true, 2, 3);
        await _scenes.StartSceneAsync(_kiosk, flash);
        await LevelsBecomeAsync(200, 255, 255);

        await _lights.RunEndedAsync(_kiosk, _run);

        await LevelsBecomeAsync(40, 255, 255);
        CollectionAssert.AreEquivalent(new[] { house, flash }, _scenes.GetRunningSceneIds(_kiosk).ToArray());

        _scenes.StopScene(flash);
        await LevelsBecomeAsync(40, 40, 0);
    }

    [TestMethod]
    public async Task AFlashWhileTheSameLightsComeRoundAgain_DoesntStartThemAgain()
    {
        SceneCue cue = Cue(await SceneAsync(100, 1));
        await FireAsync(cue);
        await _scenes.StartSceneAsync(_kiosk, await SceneAsync(255, true, 2));
        int started = 0;
        _scenes.OnSceneStarted += (_, _) => started++;

        await FireAsync(cue);

        Assert.AreEqual(0, started);
        await LevelsBecomeAsync(100, 255);
    }

    [TestMethod]
    [DataRow("scene", false)]
    [DataRow("scene", true)]
    [DataRow("fader", false)]
    [DataRow("fader", true)]
    public async Task ARealChangeDuringTheShow_StillCounts(string change, bool withAFlash)
    {
        await ShowOverTheHouseLightsAsync();
        Guid theirs = await SceneAsync(90, 3);
        Guid flash = await SceneAsync(255, true, 3);

        if (withAFlash)
        {
            await _scenes.StartSceneAsync(_kiosk, flash);
            await LevelsBecomeAsync(200, 200, 255);
        }

        await (change == "scene" ? _scenes.StartSceneAsync(_kiosk, theirs) : OnTheDeskAsync(3, 90));
        await WaitAsync(() => _levels.GetValueOrDefault(3) == 90);
        _scenes.StopScene(flash);
        await LevelsBecomeAsync(200, 200, 90);

        await _lights.RunEndedAsync(_kiosk, _run);

        await LevelsBecomeAsync(200, 200, 90);
        CollectionAssert.AreEqual(change == "scene" ? new[] { theirs } : [], _scenes.GetRunningSceneIds(_kiosk).ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task StopAllDuringTheShow_StillCounts(bool withAFlash)
    {
        await ShowOverTheHouseLightsAsync();

        if (withAFlash)
        {
            await _scenes.StartSceneAsync(_kiosk, await SceneAsync(255, true, 2));
            await LevelsBecomeAsync(200, 255, 0);
        }

        _scenes.StopAllScenesForClient(_kiosk);
        await WaitAsync(() => _scenes.GetRunningSceneIds(_kiosk).Count == 0);
        await Task.Delay(50);

        await _lights.RunEndedAsync(_kiosk, _run);

        await LevelsBecomeAsync(200, 200, 0);
        Assert.IsEmpty(_scenes.GetRunningSceneIds(_kiosk));
    }

    private static async Task WaitAsync(Func<bool> done)
    {
        DateTime until = DateTime.UtcNow.AddSeconds(5);

        while (!done() && DateTime.UtcNow < until)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(done());
    }

    [TestMethod]
    public async Task ASceneThatCantStart_IsSaid_AndTheLightsGoBack()
    {
        _levels[1] = 30;
        SceneCue missing = Cue(Guid.NewGuid());

        IReadOnlyDictionary<Guid, string> problems = await _lights.FireAsync(_kiosk, _run, Company, [missing], []);

        Assert.IsTrue(problems.ContainsKey(missing.Id));
        await _lights.RunEndedAsync(_kiosk, _run);
        await LevelsBecomeAsync(30);
    }

    [TestMethod]
    [DataRow(SceneCueLightsRun.UntilNextCue)]
    [DataRow(SceneCueLightsRun.UntilSceneEnds)]
    public async Task OneSceneAfterAnother_LeavesNothingOfTheFirst(SceneCueLightsRun run)
    {
        _levels[1] = 30;
        await FireAsync(Cue(await SceneAsync(200, 1), run));
        await LevelsBecomeAsync(200, 0);

        await FireAsync(Cue(await SceneAsync(120, 2), run));

        await LevelsBecomeAsync(30, 120);
        await _lights.RunEndedAsync(_kiosk, _run);
        await LevelsBecomeAsync(30, 0);
    }

    [TestMethod]
    [DataRow(SceneCueLightsRun.UntilNextCue)]
    [DataRow(SceneCueLightsRun.ForSeconds)]
    public async Task LightsThatCantStart_LeaveWhatWasOn(SceneCueLightsRun run)
    {
        Guid house = await SceneAsync(40, 1);
        await _scenes.StartSceneAsync(_kiosk, house);
        await LevelsBecomeAsync(40);

        await _lights.FireAsync(_kiosk, _run, Company, [Cue(Guid.NewGuid(), run)], []);
        CollectionAssert.AreEqual(new[] { house }, _scenes.GetRunningSceneIds(_kiosk).ToArray(), "before the show");

        Guid chase = await SceneAsync(100, 1);
        await FireAsync(Cue(chase));
        await _lights.FireAsync(_kiosk, _run, Company, [Cue(Guid.NewGuid(), run)], []);
        CollectionAssert.AreEqual(new[] { chase }, _scenes.GetRunningSceneIds(_kiosk).ToArray(), "the show's own");
    }

    [TestMethod]
    public async Task LightsUnderTheOnesForThisScene_ComeOnAfterIt_NotWithIt()
    {
        Guid chase = await SceneAsync(100, 1);
        Guid wash = await SceneAsync(255, 1, 2);

        await _lights.FireAsync(_kiosk, _run, Company, [Cue(wash, SceneCueLightsRun.UntilSceneEnds)], [Cue(chase)]);
        CollectionAssert.AreEqual(new[] { wash }, _scenes.GetRunningSceneIds(_kiosk).ToArray());

        await _lights.SceneEndedAsync(_kiosk, _run);
        CollectionAssert.AreEqual(new[] { chase }, _scenes.GetRunningSceneIds(_kiosk).ToArray());
        await LevelsBecomeAsync(100, 0);
    }

    [TestMethod]
    [DataRow(false, 200, 0)]
    [DataRow(true, 30, 0)]
    public async Task ATestDuringAShow_GivesTheLightsBackToTheScene_IfItsStillOn(bool sceneEnds, int first, int second)
    {
        _levels[1] = 30;
        await FireAsync(Cue(await SceneAsync(200, 1), SceneCueLightsRun.UntilSceneEnds));
        await LevelsBecomeAsync(200, 0);

        await _lights.FireAsync(_kiosk, null, Company, [Cue(await SceneAsync(120, 2), SceneCueLightsRun.ForSeconds, 1)], []);
        await LevelsBecomeAsync(30, 120);

        if (sceneEnds)
        {
            await _lights.SceneEndedAsync(_kiosk, _run);
        }

        await LevelsBecomeAsync(first, second);
        await _lights.RunEndedAsync(_kiosk, _run);
        await LevelsBecomeAsync(30, 0);
    }
}
