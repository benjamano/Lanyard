using Lanyard.Application.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.VirtualKiosk;

[TestClass]
[TestCategory(Category)]
public class MusicScenario : VirtualKioskScenario
{
    [TestMethod(DisplayName = "Plays a playlist right through, without skipping")]
    public Task Playlist() => RunAsync(async () =>
    {
        TimeSpan songLength = TimeSpan.FromSeconds(12);
        IMusicPlayerService music = Server.Services.GetRequiredService<IMusicPlayerService>();

        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);

        using SoundRecorder recorder = SoundRecorder.Start();
        await PlayAsync(clientId, songLength, TestSongs.LowTone, TestSongs.HighTone);

        // Twice round is enough to hear every join: one song to the next, and back to the first.
        await WaitUntilAsync("the server to be told the second song is playing", songLength * 2,
            () => Task.FromResult(music.GetCurrentSong(clientId)?.Name == $"{TestSongs.HighTone} Hz"));
        await WaitUntilAsync("the server to be told the first song is playing again", songLength * 2,
            () => Task.FromResult(music.GetCurrentSong(clientId)?.Name == $"{TestSongs.LowTone} Hz"));
        await Task.Delay(TimeSpan.FromSeconds(5));

        StopListening(recorder).AssertPlayedThrough(songLength, TestSongs.LowTone, TestSongs.HighTone, TestSongs.LowTone);
    });
}
