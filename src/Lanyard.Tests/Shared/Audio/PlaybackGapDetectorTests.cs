using Lanyard.Shared.Audio;

namespace Lanyard.Tests.Shared.Audio;

[TestClass]
public class PlaybackGapDetectorTests
{
    private static TimeSpan Ms(int value) => TimeSpan.FromMilliseconds(value);

    [TestMethod]
    public void AudioReady_KeptTopped_ReportsNoGap()
    {
        PlaybackGapDetector detector = new();

        Assert.AreEqual(TimeSpan.Zero, detector.AudioReady(Ms(1000), Ms(60)));
        Assert.AreEqual(TimeSpan.Zero, detector.AudioReady(Ms(1001), Ms(60)));
        Assert.AreEqual(TimeSpan.Zero, detector.AudioReady(Ms(1100), Ms(60)));
    }

    [TestMethod]
    public void AudioReady_Late_ReportsTheSilenceOnce()
    {
        PlaybackGapDetector detector = new();
        detector.AudioReady(Ms(0), Ms(60));

        Assert.AreEqual(Ms(140), detector.AudioReady(Ms(200), Ms(60)));
        Assert.AreEqual(TimeSpan.Zero, detector.AudioReady(Ms(240), Ms(60)));
    }

    [TestMethod]
    public void Pause_IsNotAGap()
    {
        PlaybackGapDetector detector = new();
        detector.AudioReady(Ms(0), Ms(300));
        detector.Pause(Ms(100));
        detector.Resume(Ms(60_000));

        // 200ms was still queued at the pause.
        Assert.AreEqual(TimeSpan.Zero, detector.AudioReady(Ms(60_150), Ms(60)));
        Assert.AreEqual(Ms(140), detector.AudioReady(Ms(60_400), Ms(60)));
    }

    [TestMethod]
    public void Start_AfterStopping_IsNotAGap()
    {
        PlaybackGapDetector detector = new();
        detector.AudioReady(Ms(0), Ms(60));
        detector.Start();

        Assert.AreEqual(TimeSpan.Zero, detector.AudioReady(Ms(60_000), Ms(60)));
    }

    [TestMethod]
    public void Queued_IsWhatIsYetToBeHeard()
    {
        PlaybackGapDetector detector = new();
        Assert.AreEqual(TimeSpan.Zero, detector.Queued(Ms(5000)));

        detector.AudioReady(Ms(1000), Ms(300));
        Assert.AreEqual(Ms(300), detector.Queued(Ms(1000)));
        Assert.AreEqual(Ms(200), detector.Queued(Ms(1100)));

        detector.Pause(Ms(1100));
        Assert.AreEqual(Ms(200), detector.Queued(Ms(60_000)));
        detector.Resume(Ms(60_000));
        Assert.AreEqual(Ms(150), detector.Queued(Ms(60_050)));
        Assert.AreEqual(TimeSpan.Zero, detector.Queued(Ms(61_000)));
    }
}
