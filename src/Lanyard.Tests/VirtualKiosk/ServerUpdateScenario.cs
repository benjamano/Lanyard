using Lanyard.Application.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NAudio.Wave;
using SkiaSharp;

namespace Lanyard.Tests.VirtualKiosk;

[TestClass]
[TestCategory(Category)]
public class ServerUpdateScenario : VirtualKioskScenario
{
    private static readonly SKColor Green = SKColor.Parse("#1F7A4D");
    private static readonly SKColor Red = SKColor.Parse("#A3283A");

    // Every kiosk goes through this each time a new version of the server is released.
    [TestMethod(DisplayName = "New server released: the music plays on and the show picks up again")]
    public Task NewServer() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        await ShowAsync(clientId, new TestScene(Green, "Now showing", TimeSpan.FromSeconds(5)), new TestScene(Red, "Coming next", TimeSpan.FromSeconds(5)));
        await SeeAsync(Green, "Before the new server");

        TimeSpan songLength = TimeSpan.FromSeconds(45);
        using SoundRecorder recorder = SoundRecorder.Start();
        await PlayAsync(clientId, songLength, TestSongs.LowTone, TestSongs.HighTone);

        // About how long a new version takes to start, and less than the kiosk waits before it goes
        // over to its saved show.
        DateTime released = DateTime.UtcNow;
        await ReleaseNewServerAsync(away: TimeSpan.FromSeconds(15));
        Note($"There was no server for {(DateTime.UtcNow - released).TotalSeconds:0} seconds.");

        await WaitUntilConnectedAsync(clientId);

        // The screen keeps its last scene while there's no server, so what's on it proves nothing.
        // The new server saying the show is running does: it only starts when the page asks it to.
        await WaitUntilAsync("the show to start on the new server", TimeSpan.FromSeconds(60),
            () => Task.FromResult(Server.Services.GetRequiredService<IProjectionProgramRunnerService>().GetRunningState(clientId, 0) is not null));
        Note($"The show was running again {(DateTime.UtcNow - released).TotalSeconds:0} seconds after the old server went.");

        await SeeAsync(Red, "After: the show's second scene");
        await SeeAsync(Green, "After: round to the first scene again");

        // What to play next is the server's choice, so the new one has to have learned the queue.
        IMusicPlayerService music = Server.Services.GetRequiredService<IMusicPlayerService>();
        await WaitUntilAsync("the new server to start the next song", songLength + TimeSpan.FromSeconds(15),
            () => Task.FromResult(music.GetCurrentSong(clientId)?.Name == $"{TestSongs.HighTone} Hz"));
        await Task.Delay(TimeSpan.FromSeconds(5));

        StopListening(recorder).AssertPlayedThrough(songLength, TestSongs.LowTone, TestSongs.HighTone);
    });

    // A release takes the server away for most of a minute, so each one catches some kiosks with a
    // song ending and nobody to say what's next. Those used to stay quiet until somebody pressed play.
    [TestMethod(DisplayName = "New server released as a song ends: the music starts again when it's back")]
    public Task NewServerAsASongEnds() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);

        TimeSpan songLength = TimeSpan.FromSeconds(25);
        using SoundRecorder recorder = SoundRecorder.Start();
        await PlayAsync(clientId, songLength, TestSongs.LowTone, TestSongs.HighTone);

        int beforeTheRelease = kiosk.Output.Count;
        DateTime released = DateTime.UtcNow;

        await ReleaseNewServerAsync(async () =>
        {
            await kiosk.Output.WaitForAsync("Reached end of track", songLength + TimeSpan.FromSeconds(10), beforeTheRelease);
            await Task.Delay(TimeSpan.FromSeconds(3));
        });

        Note($"There was no server for {(DateTime.UtcNow - released).TotalSeconds:0} seconds, and a song ended in that time.");

        // The kiosk has no saved show here, so it never goes over to its own songs: this is all
        // down to the new server hearing that the song ended.
        IMusicPlayerService music = Server.Services.GetRequiredService<IMusicPlayerService>();
        await WaitUntilAsync("the new server to start the next song", TimeSpan.FromSeconds(45),
            () => Task.FromResult(music.GetCurrentPlaybackState(clientId) == PlaybackState.Playing));
        await Task.Delay(TimeSpan.FromSeconds(5));

        IReadOnlyList<SoundStretch> heard = StopListening(recorder).Stretches(TestSongs.LowTone, TestSongs.HighTone);
        Assert.IsNotNull(heard[^1].Tone, $"The new server was told a song is playing, but there was no music at the end: {heard[^1]}");

        SoundStretch? quiet = heard.LastOrDefault(x => x.Tone is null);
        Note($"The music was off for {quiet?.Length.TotalSeconds ?? 0:0} seconds.");
    });
}
