using Microsoft.VisualStudio.TestTools.UnitTesting;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Lanyard.Tests.VirtualKiosk;

// The recorder on a real sound card, so these run where the scenarios do.
[TestClass]
[TestCategory(VirtualKioskScenario.Category)]
[DoNotParallelize]
public class SoundRecorderTests
{
    [TestInitialize]
    public void SetUp()
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(VirtualKioskScenario.ClientFolderVariable)))
        {
            Assert.Inconclusive("Needs a Windows PC set up as a virtual kiosk.");
        }
    }

    // What a PC busy opening the saved show does to it, for longer.
    [TestMethod(DisplayName = "The sound recorder is held up for a second: none of the song is missing")]
    public async Task HeldUp_LosesNothing()
    {
        SoundRecording recording = await RecordAsync(heldUpFor: TimeSpan.FromSeconds(1));

        SoundStretch song = recording.Stretches(TestSongs.LowTone, TestSongs.HighTone).Single(x => x.Tone is not null);
        Assert.AreEqual(4, song.Length.TotalSeconds, 0.05, $"Heard: {recording.Describe(TestSongs.LowTone, TestSongs.HighTone)}");
        Assert.AreEqual(TimeSpan.Zero, recording.Lost);
    }

    [TestMethod(DisplayName = "The sound recorder is held up for longer than it can manage: it knows how much is missing")]
    public async Task HeldUpTooLong_KnowsWhatItLost()
    {
        SoundRecording recording = await RecordAsync(heldUpFor: TimeSpan.FromSeconds(3));

        double heard = recording.Stretches(TestSongs.LowTone, TestSongs.HighTone).Where(x => x.Tone is not null).Sum(x => x.Length.TotalSeconds);
        Assert.IsGreaterThan(0.5, recording.Lost.TotalSeconds);
        Assert.AreEqual(4, heard + recording.Lost.TotalSeconds, 0.05);
    }

    // Four seconds of one tone, with the recorder held up from half a second into it.
    private static async Task<SoundRecording> RecordAsync(TimeSpan heldUpFor)
    {
        using SoundRecorder recorder = SoundRecorder.Start();
        using WasapiOut speakers = new(AudioClientShareMode.Shared, 200);
        speakers.Init(new SignalGenerator(48000, 2) { Type = SignalGeneratorType.Sin, Frequency = TestSongs.LowTone, Gain = 0.25 }.Take(TimeSpan.FromSeconds(4)));
        speakers.Play();
        await Task.Delay(500);

        int holdUps = 0;
        recorder.BeforeReading = () =>
        {
            if (Interlocked.Increment(ref holdUps) == 1)
            {
                Thread.Sleep(heldUpFor);
            }
        };

        await Task.Delay(TimeSpan.FromSeconds(5));

        return recorder.Stop();
    }
}
