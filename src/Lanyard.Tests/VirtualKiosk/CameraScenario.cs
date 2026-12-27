using Lanyard.Infrastructure.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.VirtualKiosk;

[TestClass]
[TestCategory(Category)]
public class CameraScenario : VirtualKioskScenario
{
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
