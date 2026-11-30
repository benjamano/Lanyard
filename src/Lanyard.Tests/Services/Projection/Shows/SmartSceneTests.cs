using System.Text.Json;
using Lanyard.App.Components.Kiosk.Show;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Parties;
using Lanyard.Application.Services.Projection.Bindings;
using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Projection.Shows;

/// <summary>Clocks, countdowns, QR codes, slideshows and "show only when…" scenes.</summary>
[TestClass]
public class SmartSceneTests
{
    private static ShowScene Scene(SceneLayerKind kind, object settings) => new()
    {
        Id = Guid.NewGuid(),
        Layout = SceneLayout.Full,
        DurationMilliseconds = 5000,
        IsActive = true,
        Layers = [new ShowSceneLayer { Id = Guid.NewGuid(), Slot = 0, Kind = kind, IsActive = true, SettingsJson = JsonSerializer.Serialize(settings, settings.GetType(), SceneLayerSettingsJson.Options) }],
    };

    private static string TimeWindow(TimeOnly start, TimeOnly end) => WidgetShowConditions.Serialize(
    [
        new AutomationRuleCondition
        {
            Id = Guid.NewGuid(),
            ConditionType = AutomationConditionType.TimeWindow,
            ParametersJson = JsonSerializer.Serialize(new TimeWindowConditionParameters(start, end)),
            IsActive = true,
        },
    ])!;

    [TestMethod]
    public void TheNewKinds_AreValidWithSensibleSettings()
    {
        Assert.IsTrue(ShowValidator.Validate([Scene(SceneLayerKind.Clock, new ClockLayerSettings())]).IsSuccess);
        Assert.IsTrue(ShowValidator.Validate([Scene(SceneLayerKind.Countdown, new CountdownLayerSettings())]).IsSuccess);
        Assert.IsTrue(ShowValidator.Validate([Scene(SceneLayerKind.QrCode, new QrCodeLayerSettings { Url = "https://play2day.co.uk/parties" })]).IsSuccess);
        Assert.IsTrue(ShowValidator.Validate([Scene(SceneLayerKind.Slideshow, new SlideshowLayerSettings { FileIds = [Guid.NewGuid()] })]).IsSuccess);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("https://")]
    [DataRow("javascript:alert(1)")]
    [DataRow("not a url")]
    public void AQrCode_NeedsAWebAddress(string url)
    {
        Assert.IsFalse(ShowValidator.Validate([Scene(SceneLayerKind.QrCode, new QrCodeLayerSettings { Url = url })]).IsSuccess);
    }

    [TestMethod]
    public void ASlideshow_NeedsPicturesAndASensibleTime()
    {
        Assert.IsFalse(ShowValidator.Validate([Scene(SceneLayerKind.Slideshow, new SlideshowLayerSettings())]).IsSuccess);
        Assert.IsFalse(ShowValidator.Validate([Scene(SceneLayerKind.Slideshow, new SlideshowLayerSettings { FileIds = [Guid.NewGuid()], SecondsEach = 1 })]).IsSuccess);
    }

    [TestMethod]
    public void SlideshowPictures_CountAsFilesTheShowUses()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();

        ShowValidator.ShowReferences refs = ShowValidator.ReferencedIds([Scene(SceneLayerKind.Slideshow, new SlideshowLayerSettings { FileIds = [a, b] })]);

        CollectionAssert.AreEquivalent(new[] { a, b }, refs.FileIds.ToArray());
    }

    [TestMethod]
    public void BadConditions_StopTheSceneSaving()
    {
        ShowScene scene = Scene(SceneLayerKind.Clock, new ClockLayerSettings());
        scene.ConditionsJson = TimeWindow(new(10, 0), new(10, 0));

        Assert.IsFalse(ShowValidator.Validate([scene]).IsSuccess, "a window that starts and ends at the same time is refused, as it is for automations");
    }

    [TestMethod]
    [DataRow(59, "0:59")]
    [DataRow(61, "1:01")]
    [DataRow(3725, "1:02:05")]
    public void Countdowns_ReadAsMinutesAndSeconds(int seconds, string expected)
    {
        Assert.AreEqual(expected, ShowTime.Format(TimeSpan.FromSeconds(seconds)));
    }

    [TestMethod]
    public async Task Conditions_AreCheckedAtTheVenuesTime()
    {
        SceneConditionService service = new(Mock.Of<ISystemDbContextFactory>(), Mock.Of<IPartyScheduleProvider>(), new LaserGameStatusStore(), NullLogger<SceneConditionService>.Instance)
        {
            // 14:30 UK in winter.
            UtcNow = () => new DateTime(2026, 11, 28, 14, 30, 0, DateTimeKind.Utc),
        };

        Assert.IsTrue(await service.IsShownAsync(TimeWindow(new(14, 0), new(15, 0)), 1));
        Assert.IsFalse(await service.IsShownAsync(TimeWindow(new(9, 0), new(12, 0)), 1));
        Assert.IsTrue(await service.IsShownAsync(null, 1), "no conditions always shows");
        Assert.IsFalse(await service.IsShownAsync("not json", 1), "unreadable conditions hide the scene");
    }

    // --- The runner skips scenes whose conditions don't hold ---

    private sealed class FakeConditions(Func<string, bool> shown) : ISceneConditionService
    {
        public Task<bool> IsShownAsync(string? conditionsJson, int companyId, CancellationToken cancellationToken = default) =>
            Task.FromResult(string.IsNullOrWhiteSpace(conditionsJson) || shown(conditionsJson));
    }

    private static async Task<(ProjectionProgramRunnerService Runner, Guid ClientId, Guid ShowId)> RunnerWithAsync(ISceneConditionService conditions, params ShowScene[] scenes)
    {
        DbContextOptions<ApplicationDbContext> options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        Mock<ISystemDbContextFactory> system = new();
        system.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(options));
        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(options));

        ShowPublishEvents events = new(NullLogger<ShowPublishEvents>.Instance);
        ShowLocks locks = new();
        ShowConversionService conversion = new(system.Object, locks, events, NullLogger<ShowConversionService>.Instance);
        ShowService shows = new(factory.Object, conversion, locks, events, NullLogger<ShowService>.Instance);

        Guid clientId = Guid.NewGuid();
        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.Clients.Add(new Client { Id = clientId, CompanyId = 0, Name = "Kiosk" });
            await ctx.SaveChangesAsync();
        }

        Guid showId = (await shows.CreateShowAsync("Show", null)).Data!.Id;
        Assert.IsTrue((await shows.SaveDraftAsync(showId, scenes)).IsSuccess);
        Assert.IsTrue((await shows.PublishAsync(showId, null)).IsSuccess);

        ProjectionProgramRunnerService runner = new(system.Object, new ProjectionBindingResolver([], Mock.Of<ILogger<ProjectionBindingResolver>>()),
            NullLogger<ProjectionProgramRunnerService>.Instance, new LaserGameStatusStore(), conversion, events, conditions)
        {
            NothingToShowWait = TimeSpan.FromMilliseconds(100),
        };

        return (runner, clientId, showId);
    }

    private static ShowScene Named(string text, string? conditions = null, int ms = 60000)
    {
        ShowScene scene = Scene(SceneLayerKind.Text, new TextLayerSettings { Text = text });
        scene.Id = Guid.Empty;
        scene.Layers[0].Id = Guid.Empty;
        scene.DurationMilliseconds = ms;
        scene.ConditionsJson = conditions;
        return scene;
    }

    private static string? TextOn(ProjectionProgramRunnerService runner, Guid clientId) =>
        runner.GetRunningState(clientId, 0)?.CurrentScene is ShowScene s ? SceneLayerSettingsJson.Deserialize<TextLayerSettings>(s.Layers[0].SettingsJson).Text : null;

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
    public async Task AScenesConditionsNotHolding_SkipsIt()
    {
        string partyOnly = TimeWindow(new(1, 0), new(2, 0));
        (ProjectionProgramRunnerService runner, Guid clientId, Guid showId) = await RunnerWithAsync(
            new FakeConditions(_ => false), Named("Party only", partyOnly), Named("Everyone"));

        await runner.StartAsync(clientId, 0, showId, true, 0, false);

        Assert.IsTrue(await WaitUntilAsync(() => TextOn(runner, clientId) == "Everyone"));
        Assert.AreEqual(1, runner.GetRunningState(clientId, 0)!.CurrentStepIndex);
        runner.Stop(clientId, 0);
    }

    [TestMethod]
    public async Task WhenNothingCanShow_TheScreenWaitsAndChecksAgain()
    {
        bool open = false;
        string condition = TimeWindow(new(1, 0), new(2, 0));
        (ProjectionProgramRunnerService runner, Guid clientId, Guid showId) = await RunnerWithAsync(
            new FakeConditions(_ => open), Named("Only when open", condition));

        await runner.StartAsync(clientId, 0, showId, true, 0, false);
        await Task.Delay(400);
        Assert.IsNull(runner.GetRunningState(clientId, 0)!.CurrentScene, "nothing on screen while nothing can show");

        open = true;

        Assert.IsTrue(await WaitUntilAsync(() => TextOn(runner, clientId) == "Only when open"));
        runner.Stop(clientId, 0);
    }

    [TestMethod]
    public async Task WhenTheSceneOnScreenStopsQualifying_AndNothingElseCan_TheScreenClears()
    {
        bool partyOn = true;
        string party = TimeWindow(new(1, 0), new(2, 0));
        (ProjectionProgramRunnerService runner, Guid clientId, Guid showId) = await RunnerWithAsync(
            new FakeConditions(_ => partyOn), Named("Party welcome", party, ms: 300));

        int? lastAnnounced = null;
        runner.OnProgramStepAdvanced += (_, _, i) => lastAnnounced = i;

        await runner.StartAsync(clientId, 0, showId, true, 0, false);
        Assert.IsTrue(await WaitUntilAsync(() => TextOn(runner, clientId) == "Party welcome"));

        partyOn = false;

        Assert.IsTrue(await WaitUntilAsync(() => runner.GetRunningState(clientId, 0)?.CurrentScene is null && lastAnnounced == -1));
        runner.Stop(clientId, 0);
    }

    [TestMethod]
    public void ACountdownToAMissingSpringHour_DoesntBreak()
    {
        Func<DateTime> was = ShowTime.UtcNow;

        try
        {
            // Sunday 29 March 2026: 01:00 to 02:00 UK doesn't happen.
            ShowTime.UtcNow = () => new DateTime(2026, 3, 29, 0, 30, 0, DateTimeKind.Utc);

            long target = ShowTime.TodayAtUnixMs(new TimeOnly(1, 30));

            Assert.AreEqual(new DateTimeOffset(2026, 3, 29, 1, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), target, "counts to 02:30 BST, an hour on");
        }
        finally
        {
            ShowTime.UtcNow = was;
        }
    }
}
