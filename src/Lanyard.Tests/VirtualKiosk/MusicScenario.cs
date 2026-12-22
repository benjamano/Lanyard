using Lanyard.Application.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.VirtualKiosk;

[TestClass]
[TestCategory(Category)]
public class MusicScenario : VirtualKioskScenario
{
    [TestMethod(DisplayName = "Plays one song after another without skipping")]
    public Task TwoSongs() => RunStepAsync(async () =>
    {
        TimeSpan songLength = TimeSpan.FromSeconds(12);
        IMusicPlayerService music = Server.Services.GetRequiredService<IMusicPlayerService>();

        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);

        using SoundRecorder recorder = SoundRecorder.Start();
        await PlayAsync(clientId, songLength, TestSongs.LowTone, TestSongs.HighTone);

        await WaitUntilAsync("the server to be told the second song is playing", songLength + TimeSpan.FromSeconds(30),
            () => Task.FromResult(music.GetCurrentSong(clientId)?.Name == $"{TestSongs.HighTone} Hz"));

        int soFar = kiosk.Output.Count;
        await kiosk.Output.WaitForAsync("Reached end of track", songLength + TimeSpan.FromSeconds(30), soFar);

        // The playlist starts again from the top, so the recording can end with a little more.
        SoundRecording recording = recorder.Stop(Path.Combine(Folder, "sound.wav"));
        IReadOnlyList<SoundStretch> heard = [.. recording.Stretches(TestSongs.LowTone, TestSongs.HighTone).SkipWhile(x => x.Tone is null)];
        string everything = string.Join(", ", heard);

        Note($"Heard: {everything}");
        Assert.IsGreaterThanOrEqualTo(3, heard.Count, $"Two songs should have been heard, but it was: {everything}");

        foreach ((SoundStretch song, int tone) in new[] { (heard[0], TestSongs.LowTone), (heard[2], TestSongs.HighTone) })
        {
            Assert.AreEqual(tone, song.Tone, $"The songs should have played in the playlist's order, but it was: {everything}");
            Assert.AreEqual(songLength.TotalSeconds, song.Length.TotalSeconds, 0.25, $"Each song should have played right through in one piece, but it was: {everything}");
        }

        Assert.IsLessThan(2, heard[1].Length.TotalSeconds, $"The next song should have started within two seconds, but it was: {everything}");
    });
}
