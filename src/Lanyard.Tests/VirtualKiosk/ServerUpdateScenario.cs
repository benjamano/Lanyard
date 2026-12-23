using Lanyard.Application.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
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
}
