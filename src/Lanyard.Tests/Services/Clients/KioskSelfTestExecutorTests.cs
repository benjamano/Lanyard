using Lanyard.Application.Services.Clients;
using Lanyard.Application.SignalR;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.Kiosk;
using Lanyard.Shared.SignalR;
using Lanyard.Tests.Services.OperationsAlerts;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Clients;

/// <summary>What a nightly test asks the kiosk, and when it raises or clears an alert.</summary>
[TestClass]
public class KioskSelfTestExecutorTests
{
    private const SelfTestParts SpeakersAndCamera = SelfTestParts.Speakers | SelfTestParts.Camera;

    private readonly Client _kiosk = new()
    {
        Id = Guid.NewGuid(),
        CompanyId = 7,
        LocationId = 3,
        Name = "Arena PC",
        MostRecentConnectionId = "now",
        ReportedClientVersion = "1.0.58",
        NightlyTestParts = SpeakersAndCamera
    };

    private readonly DbContextOptions<ApplicationDbContext> _options = SchedulingTestHelpers.GetInMemoryOptions();
    private readonly TestClock _clock = new(new DateTime(2026, 12, 28, 4, 5, 0, DateTimeKind.Utc));
    private readonly RecordingOperationsAlertWriter _alerts = new();
    private readonly Mock<IKioskCameraCheck> _cameras = new();
    private readonly Mock<ISingleClientProxy> _proxy = new();
    private readonly List<KioskSelfTestRequestDTO> _sent = [];

    private SelfTestOutcome _speakers = SelfTestOutcome.Pass;
    private SelfTestOutcome _camera = SelfTestOutcome.Pass;
    private SelfTestOutcome _beep = SelfTestOutcome.Pass;
    private bool _connected = true;
    private bool _soundTimesOut;
    private Func<Task>? _whileTesting;

    private KioskSelfTestExecutor Executor()
    {
        _proxy.Setup(p => p.InvokeCoreAsync<KioskSelfTestResultDTO>(ClientHubMethods.RunSelfTest, It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, object?[] args, CancellationToken _) =>
            {
                KioskSelfTestRequestDTO request = (KioskSelfTestRequestDTO)args[0]!;
                _sent.Add(request);

                if (_whileTesting is not null)
                {
                    await _whileTesting();
                }

                return new KioskSelfTestResultDTO
                {
                    RunId = request.RunId,
                    ClientVersion = "1.0.58",
                    Checks = _soundTimesOut ? [SelfTestRules.Check(SelfTestCheckKeys.AudioDevice, SelfTestOutcome.Fail, null, null)] :
                    [
                        .. request.Parts.HasFlag(SelfTestParts.Speakers)
                            ? new[] { SelfTestRules.Check(SelfTestCheckKeys.AudioDefault, _speakers, _speakers == SelfTestOutcome.Pass ? null : SelfTestCodes.NoDefault, null) }
                            : [],
                        .. request.Parts.HasFlag(SelfTestParts.Beep) ? new[] { SelfTestRules.Check(SelfTestCheckKeys.AudioTone, _beep, null, null) } : []
                    ]
                };
            });
        _cameras.Setup(x => x.CheckAsync(_kiosk.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [SelfTestRules.Check(SelfTestCheckKeys.CameraPicture, _camera, _camera == SelfTestOutcome.Pass ? null : SelfTestCodes.NoPicture, null)]);

        Mock<IHubContext<SignalRControlHub>> hub = new();
        hub.Setup(x => x.Clients.Client("now")).Returns(_proxy.Object);

        return new KioskSelfTestExecutor(hub.Object, _cameras.Object, _alerts, new SystemDbContextFactory(_options), new KioskFleetEventBus(), _clock, NullLogger<KioskSelfTestExecutor>.Instance)
        {
            IsConnected = _ => _connected
        };
    }

    private async Task<ClientSelfTestRun> RunAsync(SelfTestParts parts, bool isNightly = true, CancellationToken cancellationToken = default)
    {
        _clock.Advance(TimeSpan.FromMinutes(1));
        return await Executor().RunAsync(_kiosk, parts, isNightly ? null : "admin", isNightly, cancellationToken);
    }

    private async Task<List<ClientSelfTestRun>> StoredAsync()
    {
        await using ApplicationDbContext ctx = new(_options);
        return await ctx.ClientSelfTestRuns.Include(x => x.Checks).ToListAsync();
    }

    [TestMethod]
    public async Task Nightly_AsksForWhatWasPicked_AndNoGameMessages()
    {
        await RunAsync(SpeakersAndCamera);

        KioskSelfTestRequestDTO sent = _sent.Single();
        Assert.AreEqual(SpeakersAndCamera, sent.Parts, "It sends which cameras are plugged in now");
        Assert.IsFalse(sent.FlashDmx);
        Assert.IsFalse(sent.ExpectGameMessages, "The laser tag box is off at night");

        ClientSelfTestRun run = (await StoredAsync()).Single();
        Assert.IsTrue(run.IsNightly);
        Assert.AreEqual(SpeakersAndCamera, run.Parts);
        CollectionAssert.AreEqual(new[] { SelfTestCheckKeys.AudioDefault, SelfTestCheckKeys.CameraPicture }, run.Checks.OrderBy(x => x.SortOrder).Select(x => x.Key).ToArray());
    }

    [TestMethod]
    public async Task CameraNotPicked_IsntOpened_AndCameraAlone_NeedsNoChecksFromTheKiosk()
    {
        await RunAsync(SelfTestParts.Speakers);
        _cameras.Verify(x => x.CheckAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);

        ClientSelfTestRun camera = await RunAsync(SelfTestParts.Camera);
        Assert.HasCount(2, _sent);
        Assert.AreEqual(ClientSelfTestStatus.Completed, camera.Status);
        Assert.AreEqual(SelfTestCheckKeys.CameraPicture, camera.Checks.Single().Key);
        Assert.AreEqual("1.0.58", camera.ClientVersion);
    }

    [TestMethod]
    public async Task Nightly_AFailure_RaisesOneAlert_SayingWhat()
    {
        _camera = SelfTestOutcome.Fail;

        await RunAsync(SpeakersAndCamera);

        var alert = _alerts.Raised.Single();
        Assert.AreEqual(OperationsAlertType.KioskSelfTestFailed, alert.Type);
        Assert.AreEqual("Arena PC failed its nightly self-test", alert.Title);
        Assert.AreEqual("Camera: no picture", alert.Detail);
        Assert.AreEqual(3, alert.LocationId);
        Assert.AreEqual(NotificationTopic.KioskSelfTestFailed, alert.NotifyTopic);
        StringAssert.EndsWith(alert.LinkUrl, "?section=self-test");
    }

    [TestMethod]
    public async Task Nightly_AThingToCheck_IsntAFailure()
    {
        _speakers = SelfTestOutcome.Warn;

        await RunAsync(SpeakersAndCamera);

        Assert.HasCount(0, _alerts.Raised);
        Assert.HasCount(1, _alerts.Resolved);
    }

    [TestMethod]
    public async Task APassSomebodyRuns_ClearsTheAlert_OnlyIfItTestedWhatFailed()
    {
        _camera = SelfTestOutcome.Fail;
        await RunAsync(SpeakersAndCamera);
        _camera = SelfTestOutcome.Pass;

        await RunAsync(SelfTestParts.Speakers, isNightly: false);
        Assert.HasCount(0, _alerts.Resolved);

        await RunAsync(SelfTestParts.Camera, isNightly: false);
        Assert.AreEqual(KioskSelfTestExecutor.AlertKey(_kiosk.Id), _alerts.Resolved.Single().DedupKey);
        Assert.HasCount(1, _alerts.Raised);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ABeepThatFailed_StaysAnAlert_UntilItsPlayedAgain(bool isNightly)
    {
        const SelfTestParts speakersAndBeep = SelfTestParts.Speakers | SelfTestParts.Beep;
        _beep = SelfTestOutcome.Fail;
        await RunAsync(speakersAndBeep);

        // Twice, because the second one's last test has nothing wrong with it.
        _beep = SelfTestOutcome.Skipped;
        await RunAsync(speakersAndBeep, isNightly);
        await RunAsync(speakersAndBeep, isNightly);
        Assert.HasCount(0, _alerts.Resolved);

        _beep = SelfTestOutcome.Pass;
        await RunAsync(speakersAndBeep, isNightly);
        Assert.HasCount(1, _alerts.Resolved);
    }

    // Music is playing on the second night, so the beep that failed on the first isn't played.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AnotherFailureLater_DoesntHideTheFirstOne(bool isNightly)
    {
        const SelfTestParts everything = SpeakersAndCamera | SelfTestParts.Beep;
        _beep = SelfTestOutcome.Fail;
        await RunAsync(everything);

        _beep = SelfTestOutcome.Skipped;
        _camera = SelfTestOutcome.Fail;
        await RunAsync(everything);

        _camera = SelfTestOutcome.Pass;
        await RunAsync(isNightly ? everything : SelfTestParts.Camera, isNightly);
        Assert.HasCount(0, _alerts.Resolved, "The beep still hasn't been heard.");

        _beep = SelfTestOutcome.Pass;
        await RunAsync(SelfTestParts.Speakers | SelfTestParts.Beep, isNightly);
        Assert.HasCount(1, _alerts.Resolved);
    }

    [TestMethod]
    public async Task WhatFailed_CanPassInDifferentTests()
    {
        const SelfTestParts everything = SpeakersAndCamera | SelfTestParts.Beep;
        _beep = SelfTestOutcome.Fail;
        await RunAsync(everything);

        _beep = SelfTestOutcome.Pass;
        _camera = SelfTestOutcome.Fail;
        await RunAsync(everything);

        _camera = SelfTestOutcome.Pass;
        await RunAsync(SelfTestParts.Camera, isNightly: false);

        Assert.HasCount(1, _alerts.Resolved);
    }

    [TestMethod]
    public async Task FailingAgainWhenTestedByHand_DoesntLetAnotherPassClearTheAlert()
    {
        _beep = SelfTestOutcome.Fail;
        await RunAsync(SpeakersAndCamera | SelfTestParts.Beep);
        await RunAsync(SelfTestParts.Speakers | SelfTestParts.Beep, isNightly: false);

        await RunAsync(SelfTestParts.Camera, isNightly: false);

        Assert.HasCount(0, _alerts.Resolved);
    }

    [TestMethod]
    public async Task AFailureAlreadyDealtWith_DoesntHoldUpTheNextAlert()
    {
        const SelfTestParts everything = SpeakersAndCamera | SelfTestParts.Beep;
        _beep = SelfTestOutcome.Fail;
        await RunAsync(everything);
        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.OperationsAlerts.Add(new OperationsAlert
            {
                Id = Guid.NewGuid(),
                CompanyId = _kiosk.CompanyId,
                DedupKey = KioskSelfTestExecutor.AlertKey(_kiosk.Id),
                Title = "Resolved by hand",
                Status = OperationsAlertStatus.Resolved,
                ResolvedAtUtc = _clock.GetUtcNow().UtcDateTime.AddSeconds(30)
            });
            await ctx.SaveChangesAsync();
        }

        _beep = SelfTestOutcome.Skipped;
        _camera = SelfTestOutcome.Fail;
        await RunAsync(everything);
        _camera = SelfTestOutcome.Pass;
        await RunAsync(everything);

        Assert.HasCount(1, _alerts.Resolved);
    }

    [TestMethod]
    public async Task ANightThatNeverFinished_ClearsOnlyOnceWhatALaterTestFoundHasPassed()
    {
        _whileTesting = () => throw new InvalidOperationException("No answer");
        await RunAsync(SpeakersAndCamera);
        _whileTesting = null;

        _camera = SelfTestOutcome.Fail;
        await RunAsync(SpeakersAndCamera, isNightly: false);
        await RunAsync(SelfTestParts.Speakers, isNightly: false);
        Assert.HasCount(0, _alerts.Resolved, "The camera is known to be broken.");

        _camera = SelfTestOutcome.Pass;
        await RunAsync(SelfTestParts.Camera, isNightly: false);
        Assert.HasCount(1, _alerts.Resolved);
    }

    [TestMethod]
    public async Task ABeepThatWasNeverReached_HasntPassed()
    {
        _beep = SelfTestOutcome.Fail;
        await RunAsync(SpeakersAndCamera | SelfTestParts.Beep);

        _soundTimesOut = true;
        await RunAsync(SelfTestParts.Speakers | SelfTestParts.Beep, isNightly: false);
        _soundTimesOut = false;
        await RunAsync(SelfTestParts.Camera, isNightly: false);

        Assert.HasCount(0, _alerts.Resolved);
    }

    [TestMethod]
    public async Task Nightly_WhatFailedIsNoLongerPicked_ClearsTheAlert()
    {
        _camera = SelfTestOutcome.Fail;
        await RunAsync(SpeakersAndCamera);

        await RunAsync(SelfTestParts.Speakers);

        Assert.HasCount(1, _alerts.Resolved);
    }

    [TestMethod]
    public async Task ANightCutShort_DoesntChangeWhatClearsTheAlert()
    {
        _camera = SelfTestOutcome.Fail;
        await RunAsync(SpeakersAndCamera);
        _camera = SelfTestOutcome.Pass;

        _speakers = SelfTestOutcome.Fail;
        _whileTesting = () =>
        {
            _connected = false;
            return Task.CompletedTask;
        };
        await RunAsync(SpeakersAndCamera);
        _whileTesting = null;
        _connected = true;

        await RunAsync(SelfTestParts.Camera, isNightly: false);

        Assert.HasCount(1, _alerts.Resolved);
    }

    [TestMethod]
    public async Task WentOfflineDuringTheTest_IsListed_ButHasItsOwnAlert()
    {
        _speakers = SelfTestOutcome.Fail;
        _whileTesting = () =>
        {
            _connected = false;
            return Task.CompletedTask;
        };

        ClientSelfTestRun run = await RunAsync(SelfTestParts.Speakers);

        Assert.AreEqual(ClientSelfTestStatus.Failed, run.Status);
        StringAssert.Contains(run.Error, "went offline");
        Assert.HasCount(0, _alerts.Raised);
    }

    [TestMethod]
    public async Task ServerStopsDuringTheTest_IsListed_WithNoAlert()
    {
        using CancellationTokenSource stopping = new();
        _whileTesting = async () =>
        {
            await stopping.CancelAsync();
            throw new HubException("Invocation canceled by the server.");
        };

        await RunAsync(SelfTestParts.Speakers, cancellationToken: stopping.Token);

        StringAssert.Contains((await StoredAsync()).Single().Error, "server restarted");
        Assert.HasCount(0, _alerts.Raised);
    }

    [TestMethod]
    public async Task Skipped_IsListedWithItsReason_AndSaysNothingToAnyone()
    {
        await Executor().RecordSkippedAsync(_kiosk, "The kiosk was offline");

        ClientSelfTestRun run = (await StoredAsync()).Single();
        Assert.AreEqual(ClientSelfTestStatus.Skipped, run.Status);
        Assert.AreEqual("The kiosk was offline", run.Error);
        Assert.IsTrue(run.IsNightly);
        Assert.HasCount(0, _alerts.Raised);
        Assert.HasCount(0, _alerts.Resolved);
    }
}
