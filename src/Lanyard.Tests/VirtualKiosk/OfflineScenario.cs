using Lanyard.Application.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Lanyard.Tests.VirtualKiosk;

[TestClass]
[TestCategory(Category)]
public class OfflineScenario : VirtualKioskScenario
{
    private static readonly SKColor Blue = SKColor.Parse("#1B4F9C");
    private static readonly SKColor Orange = SKColor.Parse("#C2571A");

    [TestMethod(DisplayName = "Network goes down: keeps its show and music going, then goes back to the server")]
    public Task NetworkDown() => RunStepAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);

        Require(await Server.AsAdminAsync(services => services.GetRequiredService<IClientService>().UpdateOfflineFallbackSettingsAsync(clientId, enabled: true, offlineAfterSeconds: 10, cacheLimitMb: 512)),
            "Saving the offline settings");

        int beforeTheShow = kiosk.Output.Count;
        await ShowAsync(clientId, new TestScene(Blue, "Laser tag", TimeSpan.FromSeconds(5)), new TestScene(Orange, "Party food", TimeSpan.FromSeconds(5)));
        await SeeAsync(Blue, "Before: the show, from the server");
        await kiosk.Output.WaitForAsync("Offline cache: synced manifest", TimeSpan.FromSeconds(60), beforeTheShow);

        // Long enough that the first song is still going when the kiosk notices the network is down.
        await PlayAsync(clientId, TimeSpan.FromSeconds(75), TestSongs.LowTone, TestSongs.HighTone);
        await WaitUntilAsync("both songs to be saved on the kiosk", TimeSpan.FromSeconds(30), () => Task.FromResult(KioskProfile.SavedSongs() == 2));

        using SoundRecorder recorder = SoundRecorder.Start();
        int beforeTheOutage = kiosk.Output.Count;
        DateTime unplugged = DateTime.UtcNow;
        Cable.Unplug();

        await kiosk.Output.WaitForAsync("playing cached content", TimeSpan.FromSeconds(90), beforeTheOutage);
        Note($"Switched to its saved show {(DateTime.UtcNow - unplugged).TotalSeconds:0} seconds after the network went down (set to wait 10 once it notices).");

        await SeeAsync(Blue, "Network down: the saved show, first scene");
        await SeeAsync(Orange, "Network down: the saved show, second scene");
        await SeeAsync(Blue, "Network down: round to the first scene again");

        await kiosk.Output.WaitForAsync("Offline music: playing cached song", TimeSpan.FromSeconds(90), beforeTheOutage);
        await Task.Delay(TimeSpan.FromSeconds(3));
        SoundRecording recording = recorder.Stop(Path.Combine(Folder, "sound.wav"));
        double longestSilence = recording.Gaps().Select(x => x.Length.TotalSeconds).DefaultIfEmpty(0).Max();
        Note($"Longest silence while the network was down: {longestSilence:0.00} seconds.");
        Assert.IsLessThan(2, longestSilence, "The music should have carried on while the network was down.");

        int beforeTheReturn = kiosk.Output.Count;
        DateTime pluggedIn = DateTime.UtcNow;
        Cable.PlugIn();

        await kiosk.Output.WaitForAsync("handing the screens back", TimeSpan.FromSeconds(90), beforeTheReturn);
        await WaitUntilConnectedAsync(clientId);
        await SeeAsync(Orange, "Network back: the show, from the server again");
        Note($"Back on the server's show {(DateTime.UtcNow - pluggedIn).TotalSeconds:0} seconds after the network came back.");
    });
}
