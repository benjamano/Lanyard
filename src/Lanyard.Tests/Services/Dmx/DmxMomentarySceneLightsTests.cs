using Lanyard.Application.Services;
using Lanyard.Application.SignalR;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Infrastructure.Models.Dmx;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Dmx;

// What the lights are left at around a momentary scene, with the real engine and the real scene runner.
[TestClass]
public class DmxMomentarySceneLightsTests
{
    private const string Connection = "conn-1";

    private readonly Guid _kiosk = Guid.NewGuid();
    private readonly DbContextOptions<ApplicationDbContext> _options = new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options;

    // What the kiosk last heard for each channel.
    private readonly Dictionary<int, byte> _onTheLights = [];
    private readonly List<(int Channel, byte Level)> _sent = [];
    private TimeSpan _loading = TimeSpan.Zero;

    private DmxService _dmx = null!;
    private DmxSceneRunnerService _runner = null!;

    [TestInitialize]
    public async Task Initialize()
    {
        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.Clients.Add(new Client { Id = _kiosk, Name = "Arena desk" });
            await ctx.SaveChangesAsync();
        }

        _dmx = NewEngine();
        _runner = new(Factory(), _dmx, Mock.Of<IBeatClockService>(), Mock.Of<ILogger<DmxSceneRunnerService>>());
    }

    private ISystemDbContextFactory Factory()
    {
        Mock<ISystemDbContextFactory> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).Returns(async () =>
        {
            await Task.Delay(_loading);
            return new ApplicationDbContext(_options);
        });
        return factory.Object;
    }

    private DmxService NewEngine()
    {
        Mock<ISingleClientProxy> kiosk = new();
        kiosk.Setup(p => p.SendCoreAsync(DmxService.ReceiveDmxChannelValuesMethod, It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Callback((string _, object?[] args, CancellationToken _) =>
            {
                lock (_onTheLights)
                {
                    foreach (DmxChannel channel in (IReadOnlyList<DmxChannel>)args[0]!)
                    {
                        _onTheLights[channel.Address] = channel.Value;
                        _sent.Add((channel.Address, channel.Value));
                    }
                }
            })
            .Returns(Task.CompletedTask);

        Mock<IHubContext<SignalRControlHub>> hub = new();
        hub.Setup(h => h.Clients.Client(Connection)).Returns(kiosk.Object);

        Mock<IClientService> clients = new();
        clients.Setup(c => c.GetClientCurrentConnectionIdAsync(_kiosk)).ReturnsAsync(Result<string?>.Ok(Connection));

        ServiceProvider services = new ServiceCollection().AddScoped(_ => clients.Object).BuildServiceProvider();

        return new(Factory(), hub.Object, Mock.Of<ILogger<DmxService>>(), services.GetRequiredService<IServiceScopeFactory>()) { CoalesceWindow = TimeSpan.Zero };
    }

    private Task<Guid> SceneAsync(bool momentary, params (int Channel, byte Level)[] levels) => SceneAsync(momentary, loop: true, TimeSpan.FromMinutes(1), [levels]);

    private async Task<Guid> SceneAsync(bool momentary, bool loop, TimeSpan step, params (int Channel, byte Level)[][] steps)
    {
        Guid id = Guid.NewGuid();
        await using ApplicationDbContext ctx = new(_options);
        ctx.DmxScenes.Add(new DmxScene { Id = id, ClientId = _kiosk, Name = "Scene", IsActive = true, Loop = loop, IsMomentary = momentary, CreateByUserId = "u" });

        foreach ((int index, (int Channel, byte Level)[] levels) in steps.Index())
        {
            ctx.DmxSceneSteps.Add(new DmxSceneStep
            {
                Id = Guid.NewGuid(),
                SceneId = id,
                StepNumber = index + 1,
                Name = "Step",
                Duration = step,
                CreateByUserId = "u",
                ChannelValues = [.. levels.Select(l => new DmxSceneStepChannelValue { Id = Guid.NewGuid(), ChannelNumber = l.Channel, Value = l.Level, CreateByUserId = "u" })],
            });
        }

        await ctx.SaveChangesAsync();
        return id;
    }

    private async Task StartAsync(Guid scene, int channel, byte shows)
    {
        Assert.IsTrue((await _runner.StartSceneAsync(_kiosk, scene)).IsSuccess);
        await ShowsAsync(channel, shows);
    }

    private async Task StopAsync(Guid scene)
    {
        _runner.StopScene(scene);
        await UntilAsync(() => !_runner.GetRunningSceneIds(_kiosk).Contains(scene), "The scene didn't stop.");
    }

    private Task ShowsAsync(int channel, byte level) => UntilAsync(() => OnTheLights(channel) == level, $"Channel {channel} should be at {level}.");

    private byte OnTheLights(int channel)
    {
        lock (_onTheLights)
        {
            return _onTheLights.GetValueOrDefault(channel);
        }
    }

    private static async Task UntilAsync(Func<bool> done, string otherwise)
    {
        DateTime giveUp = DateTime.UtcNow.AddSeconds(5);

        while (!done())
        {
            Assert.IsTrue(DateTime.UtcNow < giveUp, otherwise);
            await Task.Delay(10);
        }
    }

    private Task DeskAsync(int channel, byte level) => _dmx.SetByHandAsync(_kiosk, [new DmxChannel { Address = channel, Value = level }]);

    [TestMethod]
    public async Task Ends_TheSceneUnderneathShowsAgainAtOnce()
    {
        Guid house = await SceneAsync(momentary: false, (1, 100), (2, 50));
        Guid strobe = await SceneAsync(momentary: true, (1, 255), (3, 255));
        await StartAsync(house, 1, 100);
        await StartAsync(strobe, 1, 255);

        await StopAsync(strobe);

        await ShowsAsync(1, 100);
        await ShowsAsync(3, 0);
        Assert.AreEqual(50, OnTheLights(2));
    }

    [TestMethod]
    public async Task StartedAgainWhileItIsOn_TheLightsNeverDrop()
    {
        Guid house = await SceneAsync(momentary: false, (1, 100));
        Guid strobe = await SceneAsync(momentary: true, (1, 255));
        await StartAsync(house, 1, 100);
        await StartAsync(strobe, 1, 255);

        _loading = TimeSpan.FromMilliseconds(100);
        lock (_onTheLights)
        {
            _sent.Clear();
        }

        await _runner.StartSceneAsync(_kiosk, strobe);
        await _runner.StartSceneAsync(_kiosk, strobe);
        await Task.Delay(200);

        lock (_onTheLights)
        {
            Assert.IsFalse(_sent.Exists(x => x is { Channel: 1, Level: not 255 }), "The lights showed what is underneath while it started again.");
        }

        // And nothing the earlier runs showed is left behind.
        await StopAsync(strobe);
        await ShowsAsync(1, 100);
    }

    [TestMethod]
    public async Task ListeningToTheLevelsUnderneath_HearsFadersButNotAFlash()
    {
        List<DmxChannel> heard = [];
        using IDisposable listening = _dmx.SubscribeToLevelsUnderneath(_kiosk, batch => { lock (heard) { heard.AddRange(batch); } });
        Guid strobe = await SceneAsync(momentary: true, (1, 255));
        await StartAsync(strobe, 1, 255);

        await _dmx.UpdateChannelValuesAsync(_kiosk, [new DmxChannel { Address = 1, Value = 60 }]);
        await StopAsync(strobe);
        await ShowsAsync(1, 60);
        await DeskAsync(2, 70);

        lock (heard)
        {
            CollectionAssert.AreEqual(new[] { (1, 60), (2, 70) }, heard.Select(c => (c.Address, (int)c.Value)).ToArray());
        }
    }

    [TestMethod]
    public async Task WithASetTime_AShortSceneThatDoesntLoopStaysOnUntilThen()
    {
        Guid flash = await SceneAsync(momentary: true, loop: false, TimeSpan.FromMilliseconds(50), [(1, 10)], [(1, 255)]);

        await _runner.StartSceneAsync(_kiosk, flash, TimeSpan.FromMilliseconds(800));
        await ShowsAsync(1, 255);
        await Task.Delay(300);

        Assert.AreEqual(255, OnTheLights(1));
        await ShowsAsync(1, 0);
        Assert.IsEmpty(_runner.GetRunningSceneIds(_kiosk));
    }

    [TestMethod]
    public async Task AKioskRepeatingWhatItWasSent_DoesntChangeTheLevelsUnderneath()
    {
        Guid strobe = await SceneAsync(momentary: true, (1, 255));
        await StartAsync(strobe, 1, 255);

        _dmx.SetChannelValue(_kiosk, 1, 255);
        await StopAsync(strobe);

        await ShowsAsync(1, 0);
    }

    [TestMethod]
    public async Task AMovingSceneUnderneath_CarriesOnUnseen_AndShowsWhereItHasGotTo()
    {
        Guid chase = await SceneAsync(momentary: false, loop: false, TimeSpan.FromMilliseconds(300), [(1, 10)], [(1, 20)]);
        Guid strobe = await SceneAsync(momentary: true, (1, 255));
        await StartAsync(chase, 1, 10);
        await StartAsync(strobe, 1, 255);

        // It plays to its end underneath.
        await UntilAsync(() => !_runner.GetRunningSceneIds(_kiosk).Contains(chase), "The chase didn't finish.");
        Assert.AreEqual(255, OnTheLights(1));

        await StopAsync(strobe);
        await ShowsAsync(1, 20);
    }

    [TestMethod]
    public async Task TheSceneUnderneathIsStopped_ItsLastLookIsLeft()
    {
        Guid house = await SceneAsync(momentary: false, (1, 100));
        Guid strobe = await SceneAsync(momentary: true, (1, 255));
        await StartAsync(house, 1, 100);
        await StartAsync(strobe, 1, 255);

        await StopAsync(house);
        await StopAsync(strobe);

        await ShowsAsync(1, 100);
    }

    [TestMethod]
    public async Task EverythingIsStopped_TheStrobeGoesAndTheRestStays()
    {
        Guid house = await SceneAsync(momentary: false, (1, 100));
        Guid strobe = await SceneAsync(momentary: true, (1, 255), (3, 255));
        await StartAsync(house, 1, 100);
        await StartAsync(strobe, 3, 255);

        _runner.StopAllScenesForClient(_kiosk);

        await ShowsAsync(1, 100);
        await ShowsAsync(3, 0);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TwoOnTheSameLights_NeitherBringsTheOtherBack(bool firstEndsFirst)
    {
        Guid house = await SceneAsync(momentary: false, (1, 100));
        Guid strobe = await SceneAsync(momentary: true, (1, 255));
        Guid blinder = await SceneAsync(momentary: true, (1, 200));
        await StartAsync(house, 1, 100);
        await StartAsync(strobe, 1, 255);
        await StartAsync(blinder, 1, 200);

        await StopAsync(firstEndsFirst ? strobe : blinder);
        // The one still on is what shows.
        await ShowsAsync(1, firstEndsFirst ? (byte)200 : (byte)255);

        await StopAsync(firstEndsFirst ? blinder : strobe);
        await ShowsAsync(1, 100);
    }

    [TestMethod]
    public async Task ALevelMovedOnTheDesk_ShowsAndIsWhatIsLeft()
    {
        Guid house = await SceneAsync(momentary: false, (1, 100));
        Guid strobe = await SceneAsync(momentary: true, (1, 255));
        await StartAsync(house, 1, 100);
        await StartAsync(strobe, 1, 255);

        await DeskAsync(1, 30);
        await ShowsAsync(1, 30);

        await StopAsync(strobe);
        await Task.Delay(100);
        Assert.AreEqual(30, OnTheLights(1));
    }

    [TestMethod]
    public async Task ALevelMovedOnTheDesk_IsLeft_EvenWhenTheStrobeWroteAgainSince()
    {
        Guid strobe = await SceneAsync(momentary: true, loop: true, TimeSpan.FromMilliseconds(50), [(1, 255)], [(1, 0)]);
        await DeskAsync(1, 100);
        await StartAsync(strobe, 1, 255);

        await DeskAsync(1, 30);
        await ShowsAsync(1, 255);

        await StopAsync(strobe);
        await ShowsAsync(1, 30);
    }

    [TestMethod]
    public async Task ABlackoutMeanwhile_KeepsTheLightsOff()
    {
        Guid house = await SceneAsync(momentary: false, (1, 100));
        Guid strobe = await SceneAsync(momentary: true, (1, 255));
        await StartAsync(house, 1, 100);
        await StartAsync(strobe, 1, 255);

        await _dmx.SetBlackoutAsync(_kiosk, true);
        await ShowsAsync(1, 0);

        await StopAsync(strobe);
        await Task.Delay(100);
        Assert.AreEqual(0, OnTheLights(1));
    }

    [TestMethod]
    public async Task TheKioskDropsMeanwhile_ItComesBackToTheLightsUnderneath()
    {
        Guid strobe = await SceneAsync(momentary: true, (1, 255), (3, 255));
        await DeskAsync(1, 100);
        await StartAsync(strobe, 3, 255);

        _dmx.ForgetConnection(Connection);
        await StopAsync(strobe);
        await _dmx.RegisterConnectionAsync(_kiosk, Connection);

        await ShowsAsync(1, 100);
        await ShowsAsync(3, 0);
    }

    [TestMethod]
    public async Task TheServerRestartsMeanwhile_TheStrobeIsNotWhatComesBack()
    {
        Guid strobe = await SceneAsync(momentary: true, (1, 255), (3, 255));
        await DeskAsync(1, 100);
        await StartAsync(strobe, 3, 255);
        await _dmx.PersistDirtyAsync();

        DmxService restarted = NewEngine();
        await restarted.RegisterConnectionAsync(_kiosk, Connection);

        await ShowsAsync(1, 100);
        await ShowsAsync(3, 0);
    }
}
