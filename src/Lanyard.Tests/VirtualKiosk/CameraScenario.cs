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
        scenes.Add(new ShowScene
        {
            SortOrder = 1,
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
        });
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

        await PlugInCameraAsync(clientId);
        await SeeCameraAsync("The camera has its power back");
    });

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
