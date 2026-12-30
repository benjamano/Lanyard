using Lanyard.Infrastructure.DTO.VideoDevices;
using Lanyard.Shared.Projection.Shows;
using Lanyard.Infrastructure.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Lanyard.Tests.VirtualKiosk;

[TestClass]
[TestCategory(Category)]
public class CameraScenario : VirtualKioskScenario
{
    private static readonly SKColor Teal = SKColor.Parse("#0B6E6E");

    // The server keeps the old page for three minutes after the app closes. Whatever that page does to
    // the camera shows within the first two and a half.
    private static readonly TimeSpan Watched = TimeSpan.FromSeconds(150);

    [TestMethod(DisplayName = "The kiosk app restarts with a camera on screen: the picture comes back and stays")]
    public Task CameraStays() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        FakeCamera first = await PlugInCameraAsync(clientId);

        await ShowDashboardAsync(clientId, new LiveCaptureWidget { ClientId = clientId, DeviceName = "fake_device_0", FillTile = true, GridW = 12, GridH = 6 });
        await SeeCameraAsync("The camera, on a dashboard");

        // The camera drops just before the app closes, so the old page is about to ask for it again when
        // its browser goes. The next camera is already there for whoever asks.
        await PlugInCameraAsync(clientId);
        await UnplugCameraAsync(first, clientId);
        await Task.Delay(TimeSpan.FromSeconds(1));

        DateTime closed = DateTime.UtcNow;
        kiosk = await RestartAsync(kiosk, clientId);
        await SeeCameraAsync("The app has restarted and the camera is back");
        Note($"The camera was back {(DateTime.UtcNow - closed).TotalSeconds:0} seconds after the app closed.");

        while (DateTime.UtcNow - closed < Watched)
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
            using DesktopScreenshot screen = Desktop.TakeScreenshot();

            if (!ShowsCamera(screen))
            {
                throw new VirtualKioskException($"The camera's picture went away {(DateTime.UtcNow - closed).TotalSeconds:0} seconds after the app restarted.");
            }
        }

        await SeeCameraAsync($"Still there {Watched.TotalSeconds:0} seconds after the restart, having never gone away");
        Assert.IsFalse(kiosk.Output.Contains("Received StartVideoPublisher"), "The kiosk was told to start its camera again, though the camera never stopped.");
    });

    [TestMethod(DisplayName = "A show goes from a full-screen camera to another scene and back, every time")]
    public Task CameraInAShow() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        await PlugInCameraAsync(clientId);

        List<ShowScene> scenes = ScenesFrom([new TestScene(Teal, "Not the camera", TimeSpan.FromSeconds(10))]);
        scenes.Add(CameraScene(clientId, sortOrder: 1));
        await ShowScenesAsync(clientId, scenes);

        for (int time = 1; time <= 3; time++)
        {
            await SeeAsync(Teal, $"The other scene, time {time}");
            await SeeCameraAsync($"The camera, time {time}");
        }

        Assert.IsFalse(kiosk.Output.Contains("Received StartVideoPublisher"), "The kiosk was told to start its camera again, though the camera never stopped.");
    });

    [TestMethod(DisplayName = "A camera's kiosk loses power: its last picture goes, and the camera comes back when it does")]
    public Task CameraLosesPower() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        FakeCamera camera = await PlugInCameraAsync(clientId);

        await ShowDashboardAsync(clientId, new LiveCaptureWidget { ClientId = clientId, DeviceName = "fake_device_0", FillTile = true, GridW = 12, GridH = 6 });
        await SeeCameraAsync("The camera, on a dashboard");

        await LosePowerAsync(camera, clientId);
    });

    [TestMethod(DisplayName = "A full-screen camera's kiosk loses power: its last picture goes, and the camera comes back when it does")]
    public Task FullScreenCameraLosesPower() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        FakeCamera camera = await PlugInCameraAsync(clientId);

        await ShowScenesAsync(clientId, [CameraScene(clientId)]);
        await SeeCameraAsync("The camera, filling the screen");

        await LosePowerAsync(camera, clientId);
    });

    [TestMethod(DisplayName = "The network blocks a full-screen camera's video: the screen says so, and goes on saying so")]
    public Task NetworkBlocksVideo() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        await PlugInCameraAsync(clientId, videoBlocked: true);

        await ShowScenesAsync(clientId, [CameraScene(clientId)]);
        await WaitUntilAsync("the screen to say why there's no picture", TimeSpan.FromSeconds(90), () =>
        {
            CheckStillBlocked();
            return Task.FromResult(HasWords());
        });

        // Long enough for it to have tried again twice.
        DateTime said = DateTime.UtcNow;
        while (DateTime.UtcNow - said < TimeSpan.FromSeconds(45))
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
            CheckStillBlocked();
            Assert.IsTrue(HasWords(), $"The screen went black {(DateTime.UtcNow - said).TotalSeconds:0} seconds after it said why there's no picture.");
        }

        using DesktopScreenshot screen = Desktop.TakeScreenshot();
        KeepPicture(screen, "The camera is on, but the network blocks its video");
    });

    [TestMethod(DisplayName = "Two places on screen want a camera that isn't on yet: the kiosk is asked for it once, and both show it")]
    public Task TwoViewersOfACameraThatIsOff() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        int soFar = ServerLogSoFar;

        await ShowDashboardAsync(clientId, HalfOfTheScreen(clientId, 0), HalfOfTheScreen(clientId, 6));
        await KioskOpensItsCameraPageAsync(clientId, soFar, TimeSpan.FromSeconds(60));

        // A second command would close the page that's opening and start another.
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.AreEqual(1, kiosk.Output.CountOf("Received StartVideoPublisher"), "The kiosk should be told to start its camera once.");

        // One picture alone would cover half of the screen.
        await PlugInCameraAsync(clientId);
        await SeeCameraAsync("The same camera, twice on one dashboard");
    });

    private static LiveCaptureWidget HalfOfTheScreen(Guid clientId, int column) =>
        new() { ClientId = clientId, DeviceName = "fake_device_0", FillTile = true, GridX = column, GridW = 6, GridH = 6 };

    private async Task LosePowerAsync(FakeCamera camera, Guid clientId)
    {
        int soFar = ServerLogSoFar;
        await camera.CutPowerAsync();
        DateTime cut = DateTime.UtcNow;

        // The browser takes about ten seconds to be sure the picture has stopped.
        await WaitUntilAsync("the camera's last picture to go", TimeSpan.FromSeconds(35), () =>
        {
            using DesktopScreenshot screen = Desktop.TakeScreenshot();
            return Task.FromResult(!ShowsCamera(screen));
        });

        Note($"The last picture went {(DateTime.UtcNow - cut).TotalSeconds:0} seconds after the camera lost power.");
        using (DesktopScreenshot gone = Desktop.TakeScreenshot())
        {
            KeepPicture(gone, "The camera has no power, and its last picture has gone");
        }

        // The server used to wait a minute for the page that had gone before it asked for another.
        await KioskOpensItsCameraPageAsync(clientId, soFar, TimeSpan.FromSeconds(45));
        Note($"The kiosk had opened its camera page again {(DateTime.UtcNow - cut).TotalSeconds:0} seconds after the camera lost power.");

        await PlugInCameraAsync(clientId);
        DateTime back = DateTime.UtcNow;
        await SeeCameraAsync("The camera has its power back");
        Note($"The camera was on screen {(DateTime.UtcNow - back).TotalSeconds:0} seconds after its power came back.");
    }

    // If the picture gets through, the scenario hasn't tried what it's here to try.
    private void CheckStillBlocked()
    {
        if (CameraHasConnected)
        {
            throw new VirtualKioskException("The pretend camera connected, so its video was never blocked on this PC. That's a fault in this scenario (see FakeCamera), not in Lanyard.");
        }
    }

    // On a black screen, where a camera would be.
    private static bool HasWords()
    {
        using DesktopScreenshot screen = Desktop.TakeScreenshot();
        return screen.ShareOf(SKColors.Black) is > 0.8 and < 0.9995;
    }

    private static ShowScene CameraScene(Guid clientId, int sortOrder = 0) => new()
    {
        SortOrder = sortOrder,
        Name = "The camera",
        Layout = SceneLayout.Full,
        BackgroundKind = SceneBackgroundKind.Colour,
        BackgroundColour = "#000000",
        Transition = SceneTransition.Cut,
        AdvanceKind = SceneAdvanceKind.AfterTime,
        DurationMilliseconds = 15_000,
        Layers =
        [
            new ShowSceneLayer
            {
                Kind = SceneLayerKind.Camera,
                SettingsJson = SceneLayerSettingsJson.Serialize(new CameraLayerSettings { VideoDevice = VideoDeviceParameterValue.Format(clientId, "fake_device_0") })
            }
        ]
    };

    private static bool ShowsCamera(DesktopScreenshot screen) => screen.ShareOf(FakeCamera.Colour) > 0.8;

    private async Task SeeCameraAsync(string caption)
    {
        await WaitUntilAsync($"\"{caption}\"", TimeSpan.FromSeconds(90), () =>
        {
            using DesktopScreenshot screen = Desktop.TakeScreenshot();
            return Task.FromResult(ShowsCamera(screen) && Desktop.InFrontOf(KioskProfile.ClientProcessName) is null);
        });

        using DesktopScreenshot seen = Desktop.TakeScreenshot();
        KeepPicture(seen, caption);
    }
}
