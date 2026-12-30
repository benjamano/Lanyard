using System.Diagnostics;
using Lanyard.Application.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NAudio.Wave;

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

    [TestMethod(DisplayName = "A song's file is damaged: the music goes on to the next one")]
    public Task DamagedSong() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);

        using SoundRecorder recorder = SoundRecorder.Start();
        await PlayAsync(clientId, TimeSpan.FromSeconds(10), TestSongs.LowTone, TestSongs.Damaged, TestSongs.AlsoDamaged, TestSongs.HighTone);
        await Task.Delay(TimeSpan.FromSeconds(28));

        SoundRecording recording = StopListening(recorder);
        int?[] heard = [.. recording.Stretches(TestSongs.LowTone, TestSongs.HighTone).Where(x => x.Tone is not null).Select(x => x.Tone).Take(2)];
        CollectionAssert.AreEqual(new int?[] { TestSongs.LowTone, TestSongs.HighTone }, heard,
            $"The song after the damaged ones should have played, but this was heard: {recording.Describe(TestSongs.LowTone, TestSongs.HighTone)}");
    });

    // Too soon after the last song's end for the server to believe this one has ended too.
    [TestMethod(DisplayName = "A jingle lasts only a second: the music goes on to the next song")]
    public Task ShortSong() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);

        using SoundRecorder recorder = SoundRecorder.Start();
        await PlayAsync(clientId, TimeSpan.FromSeconds(10), TestSongs.LowTone, TestSongs.Jingle, TestSongs.HighTone);
        await Task.Delay(TimeSpan.FromSeconds(20));

        SoundRecording recording = StopListening(recorder);
        int[] tones = [TestSongs.LowTone, TestSongs.Jingle, TestSongs.HighTone];
        int?[] heard = [.. recording.Stretches(tones).Where(x => x.Tone is not null).Select(x => x.Tone).Take(3)];
        CollectionAssert.AreEqual(new int?[] { TestSongs.LowTone, TestSongs.Jingle, TestSongs.HighTone }, heard,
            $"The song after the jingle should have played, but this was heard: {recording.Describe(tones)}");
    });

    // The kiosk waits a moment before asking for the song after a very short one.
    [TestMethod(DisplayName = "Paused just after a jingle ends: the next song doesn't start by itself")]
    public Task PauseAfterShortSong() => RunAsync(async () =>
    {
        IMusicPlayerService music = Server.Services.GetRequiredService<IMusicPlayerService>();

        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);

        using SoundRecorder recorder = SoundRecorder.Start();
        await PlayAsync(clientId, TimeSpan.FromSeconds(10), TestSongs.LowTone, TestSongs.Jingle, TestSongs.HighTone);

        bool IsJingle(PlaybackState state) =>
            music.GetCurrentSong(clientId)?.Name == $"{TestSongs.Jingle} Hz" && music.GetCurrentPlaybackState(clientId) == state;

        await WaitUntilAsync("the jingle to play", TimeSpan.FromSeconds(20), () => Task.FromResult(IsJingle(PlaybackState.Playing)));
        await WaitUntilAsync("the jingle to end", TimeSpan.FromSeconds(5), () => Task.FromResult(IsJingle(PlaybackState.Stopped)));
        Require(await music.Pause(clientId), "Pausing");
        await Task.Delay(TimeSpan.FromSeconds(6));

        SoundRecording recording = StopListening(recorder);
        int[] tones = [TestSongs.LowTone, TestSongs.Jingle, TestSongs.HighTone];
        int?[] heard = [.. recording.Stretches(tones).Where(x => x.Tone is not null).Select(x => x.Tone)];
        CollectionAssert.AreEqual(new int?[] { TestSongs.LowTone, TestSongs.Jingle }, heard,
            $"Nothing should have played after the jingle, but this was heard: {recording.Describe(tones)}");
    });

    [TestMethod(DisplayName = "The kiosk's saved copy of a song is damaged: it fetches a good one and plays it")]
    public Task DamagedSavedCopy() => RunAsync(async () =>
    {
        TimeSpan songLength = TimeSpan.FromSeconds(15);
        string saved = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "LanyardCache");
        IMusicPlayerService music = Server.Services.GetRequiredService<IMusicPlayerService>();

        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);

        using SoundRecorder recorder = SoundRecorder.Start();
        await PlayAsync(clientId, songLength, TestSongs.LowTone, TestSongs.HighTone);

        string playing = $"{music.GetCurrentSong(clientId)!.Id}.mp3";
        string? next = null;
        await WaitUntilAsync("the kiosk to save the second song", TimeSpan.FromSeconds(10), () =>
        {
            next = Directory.GetFiles(saved, "*.mp3").SingleOrDefault(x => Path.GetFileName(x) != playing);
            return Task.FromResult(next is not null);
        });
        await File.WriteAllTextAsync(next!, "This isn't a song.");

        await Task.Delay(songLength + TimeSpan.FromSeconds(5));
        StopListening(recorder).AssertPlayedThrough(songLength, TestSongs.LowTone, TestSongs.HighTone);
    });

    [TestMethod(DisplayName = "Every song's file is damaged: the server is told the music has stopped")]
    public Task EverySongDamaged() => RunAsync(async () =>
    {
        IMusicPlayerService music = Server.Services.GetRequiredService<IMusicPlayerService>();

        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);

        await PlayAsync(clientId, TimeSpan.FromSeconds(10), TestSongs.Damaged, TestSongs.AlsoDamaged, TestSongs.DamagedToo);
        await kiosk.Output.WaitForAsync("in a row couldn't be played", TimeSpan.FromSeconds(30));

        // Long enough for another try, if there was going to be one.
        await Task.Delay(TimeSpan.FromSeconds(6));
        Assert.AreEqual(PlaybackState.Stopped, music.GetCurrentPlaybackState(clientId), "Lanyard should show that nothing is playing.");
    });

    // The PC at a venue holds everything up now and then. The song is decoded ahead of time so that
    // isn't heard.
    [TestMethod(DisplayName = "PC too busy for a second at a time: the music doesn't skip")]
    public Task BusyPcKeepsPlaying() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);

        using SoundRecorder recorder = SoundRecorder.Start();
        await PlayAsync(clientId, TimeSpan.FromSeconds(60), TestSongs.LowTone);

        for (int i = 0; i < 4; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(4));
            await BusyPc.ForAsync(TimeSpan.FromSeconds(1));
        }

        await Task.Delay(TimeSpan.FromSeconds(3));

        SoundRecording heard = StopListening(recorder);
        IReadOnlyList<SoundStretch> stretches = [.. heard.Stretches(TestSongs.LowTone).SkipWhile(x => x.Tone is null)];
        Assert.HasCount(1, stretches, $"The song should have played without a break, but this was heard: {heard.Describe(TestSongs.LowTone)}");
    });

    // Several seconds of the song are always decoded already, none of which may be heard after these.
    [TestMethod(DisplayName = "Moving along a song, and pausing it, are heard straight away")]
    public Task SeekAndPause() => RunAsync(async () =>
    {
        TimeSpan songLength = TimeSpan.FromSeconds(40);
        TimeSpan leftAfterSeek = TimeSpan.FromSeconds(3);
        TimeSpan pausedFor = TimeSpan.FromSeconds(3);
        IMusicPlayerService music = Server.Services.GetRequiredService<IMusicPlayerService>();

        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);

        using SoundRecorder recorder = SoundRecorder.Start();
        Stopwatch playing = Stopwatch.StartNew();
        await PlayAsync(clientId, songLength, TestSongs.LowTone, TestSongs.HighTone);
        await Task.Delay(TimeSpan.FromSeconds(3));

        Require(await music.Seek(clientId, (songLength - leftAfterSeek).TotalSeconds), "Moving along the song");
        TimeSpan firstSongAtMost = playing.Elapsed + leftAfterSeek + TimeSpan.FromSeconds(1.5);

        await WaitUntilAsync("the server to be told the second song is playing", TimeSpan.FromSeconds(15),
            () => Task.FromResult(music.GetCurrentSong(clientId)?.Name == $"{TestSongs.HighTone} Hz"));
        await Task.Delay(TimeSpan.FromSeconds(3));

        Require(await music.Pause(clientId), "Pausing");
        await Task.Delay(pausedFor);
        Require(await music.Play(clientId), "Carrying on");
        await Task.Delay(TimeSpan.FromSeconds(3));

        SoundRecording recording = StopListening(recorder);
        IReadOnlyList<SoundStretch> heard = recording.Stretches(TestSongs.LowTone, TestSongs.HighTone);
        string butHeard = $"but this was heard: {recording.Describe(TestSongs.LowTone, TestSongs.HighTone)}";

        // To the last of it, in case there's a moment's silence where it moved along.
        TimeSpan firstSong = heard.Last(x => x.Tone == TestSongs.LowTone).End - heard.First(x => x.Tone == TestSongs.LowTone).Start;
        Assert.IsLessThan(firstSongAtMost.TotalSeconds, firstSong.TotalSeconds, $"The first song had {leftAfterSeek.TotalSeconds:0} seconds left after moving along it, {butHeard}");

        SoundStretch quiet = heard.SkipWhile(x => x.Tone != TestSongs.HighTone).First(x => x.Tone is null);
        Assert.AreEqual(pausedFor.TotalSeconds, quiet.Length.TotalSeconds, 1, $"It was paused for {pausedFor.TotalSeconds:0} seconds, {butHeard}");
        Assert.AreEqual(TestSongs.HighTone, heard[^1].Tone, $"The second song should have carried on, {butHeard}");
    });
}
