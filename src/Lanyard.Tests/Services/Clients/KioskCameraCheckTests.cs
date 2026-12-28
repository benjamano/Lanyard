using Lanyard.Application.Services.Clients;
using Lanyard.Application.Services.VideoStreaming;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.VideoDevices;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.Kiosk;
using Lanyard.Shared.Projection.Shows;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Clients;

/// <summary>Which cameras are checked, and that every one opened is let go of again whatever happens.</summary>
[TestClass]
public class KioskCameraCheckTests
{
    private static readonly Guid KioskId = Guid.NewGuid();

    private readonly DbContextOptions<ApplicationDbContext> _options = SchedulingTestHelpers.GetInMemoryOptions();
    private readonly Mock<IVideoStreamSignalingService> _video = new();
    private readonly List<string> _opened = [];
    private readonly List<Guid> _ended = [];

    // What the kiosk does when it's asked for a camera.
    private Func<IVideoViewerHandle, Guid, CancellationToken, Task<Result<Guid>>> _open = async (viewer, id, _) =>
    {
        await viewer.FirstFrameAsync(id, "first frame 1920x1080 after 300ms");
        return Result<Guid>.Ok(id);
    };

    [TestInitialize]
    public async Task SetupAsync()
    {
        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.Clients.Add(new Client { Id = KioskId, CompanyId = 7, Name = "Arena PC" });
            await ctx.SaveChangesAsync();
        }

        _video.Setup(x => x.CreateStaffSessionAsync(KioskId, It.IsAny<string>(), false, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IVideoViewerHandle>(), It.IsAny<CancellationToken>()))
            .Returns((Guid _, string camera, bool _, int _, int _, IVideoViewerHandle viewer, CancellationToken token) =>
            {
                _opened.Add(camera);
                return _open(viewer, Guid.NewGuid(), token);
            });
        _video.Setup(x => x.EndSessionAsync(It.IsAny<Guid>())).Callback((Guid id) => _ended.Add(id)).Returns(Task.CompletedTask);
    }

    private KioskCameraCheck Check() => new(_video.Object, new SystemDbContextFactory(_options), NullLogger<KioskCameraCheck>.Instance)
    {
        StartTimeout = TimeSpan.FromMilliseconds(200),
        PictureTimeout = TimeSpan.FromMilliseconds(200)
    };

    private async Task PlugInAsync(params string[] cameras)
    {
        await using ApplicationDbContext ctx = new(_options);
        ctx.ClientAvailableVideoDevices.AddRange(cameras.Select(x => new ClientAvailableVideoDevice { Id = Guid.NewGuid(), ClientId = KioskId, DeviceName = x, IsActive = true }));
        await ctx.SaveChangesAsync();
    }

    private async Task ShowOnDashboardAsync(string camera, bool isActive = true)
    {
        await using ApplicationDbContext ctx = new(_options);
        ctx.Dashboards.Add(new Dashboard
        {
            Id = Guid.NewGuid(),
            Name = "Lobby",
            IsActive = isActive,
            Widgets = [new LiveCaptureWidget { Id = Guid.NewGuid(), ClientId = KioskId, DeviceName = camera, IsActive = true }]
        });
        await ctx.SaveChangesAsync();
    }

    private async Task WaitForEndAsync(int count = 1)
    {
        for (int i = 0; i < 100 && _ended.Count < count; i++)
        {
            await Task.Delay(20);
        }

        Assert.HasCount(count, _ended);
    }

    [TestMethod]
    public async Task APicture_Passes_AndTheCameraIsLetGoOf()
    {
        await PlugInAsync("Webcam");

        KioskSelfTestCheckDTO check = (await Check().CheckAsync(KioskId)).Single();

        Assert.AreEqual(SelfTestOutcome.Pass, check.Outcome);
        StringAssert.Contains(check.Detail, "1920x1080");
        await WaitForEndAsync();
    }

    [TestMethod]
    public async Task NoPicture_Fails_AndTheCameraIsLetGoOf()
    {
        await PlugInAsync("Webcam");
        _open = (_, id, _) => Task.FromResult(Result<Guid>.Ok(id));

        KioskSelfTestCheckDTO check = (await Check().CheckAsync(KioskId)).Single();

        Assert.AreEqual(SelfTestOutcome.Fail, check.Outcome);
        Assert.AreEqual(SelfTestCodes.NoPicture, check.Code);
        await WaitForEndAsync();
    }

    [TestMethod]
    public async Task StartsAfterItWasGivenUpOn_IsStillLetGoOf()
    {
        await PlugInAsync("Webcam");
        TaskCompletionSource<Result<Guid>> late = new();
        _open = (_, _, _) => late.Task;

        KioskSelfTestCheckDTO check = (await Check().CheckAsync(KioskId)).Single();

        Assert.AreEqual(SelfTestCodes.CameraNotStarted, check.Code);
        Assert.HasCount(0, _ended);
        late.SetResult(Result<Guid>.Ok(Guid.NewGuid()));
        await WaitForEndAsync();
    }

    [TestMethod]
    public async Task ServerStopsDuringTheCheck_LetsGoOfTheCamera()
    {
        await PlugInAsync("Webcam");
        using CancellationTokenSource stopping = new();
        _open = async (_, id, _) =>
        {
            await stopping.CancelAsync();
            return Result<Guid>.Ok(id);
        };

        await Assert.ThrowsAsync<OperationCanceledException>(() => Check().CheckAsync(KioskId, stopping.Token));

        await WaitForEndAsync();
    }

    [TestMethod]
    public async Task ACameraThatWontStart_SaysWhy()
    {
        await PlugInAsync("Webcam");
        _open = (_, _, _) => Task.FromResult(Result<Guid>.Fail("Another program is using it."));

        KioskSelfTestCheckDTO check = (await Check().CheckAsync(KioskId)).Single();

        Assert.AreEqual(SelfTestCodes.CameraNotStarted, check.Code);
        StringAssert.Contains(check.Detail, "Another program is using it.");
    }

    [TestMethod]
    public async Task ACameraThatStopsBeforeItsPicture_FailsStraightAway()
    {
        await PlugInAsync("Webcam");
        _open = async (viewer, id, _) =>
        {
            await viewer.SessionEndedAsync(id, "Video source disconnected.");
            return Result<Guid>.Ok(id);
        };

        KioskSelfTestCheckDTO check = (await Check().CheckAsync(KioskId)).Single();

        Assert.AreEqual(SelfTestCodes.NoPicture, check.Code);
        StringAssert.Contains(check.Detail, "stopped before a picture came");
        await WaitForEndAsync();
    }

    [TestMethod]
    public async Task OnlyTheCamerasLanyardShows_WhenThereAreAny()
    {
        await PlugInAsync("Laptop webcam", "Capture card", "Party cam", "Stage cam");
        await ShowOnDashboardAsync("Capture card");
        await ShowOnDashboardAsync("Laptop webcam", isActive: false);

        await using (ApplicationDbContext ctx = new(_options))
        {
            ShowRevision Revision(ShowRevisionState state, string camera, bool named = true) => new()
            {
                Id = Guid.NewGuid(),
                State = state,
                ProjectionProgram = new ProjectionProgram { Id = Guid.NewGuid(), CompanyId = 7, Name = camera, IsActive = true },
                Scenes =
                [
                    new ShowScene
                    {
                        Id = Guid.NewGuid(),
                        IsActive = true,
                        Layers =
                        [
                            new ShowSceneLayer
                            {
                                Id = Guid.NewGuid(),
                                IsActive = true,
                                Kind = SceneLayerKind.Camera,
                                SettingsJson = SceneLayerSettingsJson.Serialize(new CameraLayerSettings { VideoDevice = named ? VideoDeviceParameterValue.Format(KioskId, camera) : camera })
                            }
                        ]
                    }
                ]
            };
            ctx.ShowRevisions.AddRange(Revision(ShowRevisionState.Published, "Party cam"), Revision(ShowRevisionState.Draft, "Laptop webcam"),
                // From before shows named the kiosk: one this kiosk has, and one it doesn't.
                Revision(ShowRevisionState.Published, "Stage cam", named: false), Revision(ShowRevisionState.Published, "Bar cam", named: false));
            await ctx.SaveChangesAsync();
        }

        Assert.HasCount(3, await Check().CheckAsync(KioskId));
        CollectionAssert.AreEqual(new[] { "Capture card", "Party cam", "Stage cam" }, _opened);
    }

    [TestMethod]
    public async Task AShownCameraThatIsUnplugged_Fails_WithoutOpeningAnother()
    {
        await PlugInAsync("Laptop webcam");
        await ShowOnDashboardAsync("Capture card");

        KioskSelfTestCheckDTO check = (await Check().CheckAsync(KioskId)).Single();

        Assert.AreEqual(SelfTestCodes.CameraMissing, check.Code);
        Assert.HasCount(0, _opened);
    }

    [TestMethod]
    public async Task NoCamera_IsNotSetUp()
    {
        Assert.AreEqual(SelfTestOutcome.NotConfigured, (await Check().CheckAsync(KioskId)).Single().Outcome);
    }
}
