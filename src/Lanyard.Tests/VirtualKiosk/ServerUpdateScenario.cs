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
    [TestMethod(DisplayName = "Server restarts: the music plays on and the show picks up again")]
    public Task ServerRestarts() => RunStepAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        await ShowAsync(clientId, new TestScene(Green, "Now showing", TimeSpan.FromSeconds(5)), new TestScene(Red, "Coming next", TimeSpan.FromSeconds(5)));
        await SeeAsync(Green, "Before the server restarts");

        TimeSpan songLength = TimeSpan.FromSeconds(45);
        using SoundRecorder recorder = SoundRecorder.Start();
        await PlayAsync(clientId, songLength, TestSongs.LowTone, TestSongs.HighTone);
        await WaitUntilAsync("both songs to be saved on the kiosk", TimeSpan.FromSeconds(30), () => Task.FromResult(KioskProfile.SavedSongs() == 2));

        DateTime stopped = DateTime.UtcNow;
        await RestartServerAsync();
        Note($"The server was away for {(DateTime.UtcNow - stopped).TotalSeconds:0} seconds.");

        await WaitUntilConnectedAsync(clientId);

        // The screen keeps its last scene while the server is away, so what's on it proves nothing.
        // The new server saying the show is running does: it only starts when the page asks it to.
        await WaitUntilAsync("the show to start on the new server", TimeSpan.FromSeconds(60),
            () => Task.FromResult(Server.Services.GetRequiredService<IProjectionProgramRunnerService>().GetRunningState(clientId, 0) is not null));
        Note($"The show was running again {(DateTime.UtcNow - stopped).TotalSeconds:0} seconds after the server went away.");

        await SeeAsync(Red, "After: the show's second scene");
        await SeeAsync(Green, "After: round to the first scene again");

        // What to play next is the server's choice, so the new one has to have learned the queue.
        IMusicPlayerService music = Server.Services.GetRequiredService<IMusicPlayerService>();
        await WaitUntilAsync("the new server to start the next song", songLength,
            () => Task.FromResult(music.GetCurrentSong(clientId)?.Name == $"{TestSongs.HighTone} Hz"));
        await Task.Delay(TimeSpan.FromSeconds(3));

        SoundRecording recording = recorder.Stop(Path.Combine(Folder, "sound.wav"));
        IReadOnlyList<SoundStretch> heard = [.. recording.Stretches(TestSongs.LowTone, TestSongs.HighTone).SkipWhile(x => x.Tone is null)];
        string everything = string.Join(", ", heard);
        Note($"Heard: {everything}");

        Assert.AreEqual(songLength.TotalSeconds, heard[0].Length.TotalSeconds, 0.25, $"The song should have played right through the restart, but it was: {everything}");
        Assert.IsTrue(heard.Any(x => x.Tone == TestSongs.HighTone), $"The next song should have followed it, but it was: {everything}");
    });
}
