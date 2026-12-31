using Lanyard.Application.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.VirtualKiosk;

[TestClass]
[TestCategory(Category)]
public class LightingScenario : VirtualKioskScenario
{
    // A faulty lighting adapter once left its driver never answering. The kiosk waited for it before
    // it would say that a song had ended, so staff had to press next after every song.
    [TestMethod(DisplayName = "Lighting adapter's driver gets stuck: the music still goes on to the next song")]
    public Task StuckDriver() => RunAsync(async () =>
    {
        TimeSpan songLength = TimeSpan.FromSeconds(12);
        IMusicPlayerService music = Server.Services.GetRequiredService<IMusicPlayerService>();

        KioskProcess kiosk = StartKiosk(settings: StuckLightingDriver());
        Guid clientId = await PairAsync(kiosk);

        using SoundRecorder recorder = SoundRecorder.Start();
        await PlayAsync(clientId, songLength, TestSongs.LowTone, TestSongs.HighTone);

        await WaitUntilAsync("the server to be told the second song is playing", songLength * 2,
            () => Task.FromResult(music.GetCurrentSong(clientId)?.Name == $"{TestSongs.HighTone} Hz"));
        await Task.Delay(TimeSpan.FromSeconds(5));

        StopListening(recorder).AssertPlayedThrough(songLength, TestSongs.LowTone, TestSongs.HighTone);

        // Otherwise the pretend driver was never found, and this showed nothing.
        await kiosk.Output.WaitForAsync("Sending the list of DMX devices to the server got stuck", TimeSpan.FromSeconds(30));
    });
}
