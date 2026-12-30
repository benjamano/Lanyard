using System.Net;
using System.Net.Sockets;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Lanyard.Tests.VirtualKiosk;

// The virtual kiosk's own eyes and ears, checked against faults made on purpose. These need no kiosk
// and run everywhere: a scenario that can't see a fault would pass whatever the kiosk did.
[TestClass]
public class VirtualKioskHarnessTests
{
    private const int SampleRate = 48000;

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void Sound_TwoSongsWithAPauseBetween_NamesEachSongAndTheGap()
    {
        SoundRecording recording = new([.. Silence(0.5), .. Tone(440, 2), .. Silence(0.3), .. Tone(660, 2), .. Silence(0.5)], SampleRate);

        string[] stretches = [.. recording.Stretches(440, 660).Select(x => x.ToString())];

        CollectionAssert.AreEqual(new[] { "silence 0.00-0.50 s", "440 Hz 0.50-2.50 s", "silence 2.50-2.80 s", "660 Hz 2.80-4.80 s", "silence 4.80-5.30 s" }, stretches);
    }

    [TestMethod]
    public void Sound_OneMissedBuffer_IsHeardAsAGap()
    {
        // 60 ms is one of the kiosk's sound buffers.
        SoundRecording recording = new([.. Tone(440, 1), .. Silence(0.06), .. Tone(440, 1)], SampleRate);

        Assert.AreEqual(0.06, recording.Stretches(440, 660).Single(x => x.Tone is null).Length.TotalSeconds, 0.011);
    }

    [TestMethod]
    public void Sound_SecondSongStartingStraightAfterTheFirst_IsStillTwoSongs()
    {
        SoundRecording recording = new([.. Tone(440, 1), .. Tone(660, 1)], SampleRate);

        CollectionAssert.AreEqual(new int?[] { 440, 660 }, recording.Stretches(440, 660).Select(x => x.Tone).ToArray());
    }

    [TestMethod]
    public void Sound_QuietMusic_IsNotTakenForSilence()
    {
        SoundRecording recording = new([.. Tone(440, 1, loudness: 0.01)], SampleRate);

        Assert.AreEqual(440, recording.Stretches(440, 660).Single().Tone);
    }

    [TestMethod]
    public void Sound_NothingPlayed_IsAllSilence()
    {
        SoundRecording recording = new([.. Silence(2)], SampleRate);

        Assert.IsNull(recording.Stretches(440, 660).Single().Tone);
    }

    [TestMethod]
    public void Sound_PlaylistPlayedThrough_Passes()
    {
        SoundRecording recording = new([.. Silence(1), .. Tone(440, 2), .. Silence(0.1), .. Tone(660, 2), .. Silence(0.1), .. Tone(440, 4)], SampleRate);

        recording.AssertPlayedThrough(TimeSpan.FromSeconds(2), 440, 660, 440);
    }

    // What the kiosk did when its server came back just before a song ended.
    [TestMethod]
    public void Sound_NextSongStopsStraightAwayAndNothingFollows_Fails()
    {
        SoundRecording recording = new([.. Tone(440, 2), .. Silence(0.1), .. Tone(660, 0.3), .. Silence(14)], SampleRate);

        AssertFailedException failure = Assert.ThrowsExactly<AssertFailedException>(() => recording.AssertPlayedThrough(TimeSpan.FromSeconds(2), 440, 660));
        StringAssert.Contains(failure.Message, "660 Hz 2.10-2.40 s, silence 2.40-16.40 s");
    }

    [TestMethod]
    public void Sound_SkipInTheMiddleOfASong_Fails()
    {
        SoundRecording recording = new([.. Tone(440, 1), .. Silence(0.06), .. Tone(440, 1), .. Tone(660, 4)], SampleRate);

        Assert.ThrowsExactly<AssertFailedException>(() => recording.AssertPlayedThrough(TimeSpan.FromSeconds(2), 440, 660));
    }

    [TestMethod]
    public void Sound_SongCutShort_Fails()
    {
        SoundRecording recording = new([.. Tone(440, 1), .. Tone(660, 4)], SampleRate);

        Assert.ThrowsExactly<AssertFailedException>(() => recording.AssertPlayedThrough(TimeSpan.FromSeconds(2), 440, 660));
    }

    [TestMethod]
    public void Sound_NothingPlayed_Fails()
    {
        SoundRecording recording = new([.. Silence(5)], SampleRate);

        AssertFailedException failure = Assert.ThrowsExactly<AssertFailedException>(() => recording.AssertPlayedThrough(TimeSpan.FromSeconds(2), 440));
        StringAssert.Contains(failure.Message, "nothing at all");
    }

    [TestMethod]
    public void Screen_FilledEdgeToEdge_IsRecognised()
    {
        using DesktopScreenshot screen = Screen(canvas => canvas.DrawRect(600, 400, 700, 200, Paint(SKColors.White)));

        Assert.IsNull(screen.WrongWith(SKColors.Teal));
        Assert.IsGreaterThan(0.9, screen.ShareOf(SKColors.Teal));
    }

    [TestMethod]
    public void Screen_WithTheTaskbarShowing_SaysWhichEdgeIsWrong()
    {
        using DesktopScreenshot screen = Screen(canvas => canvas.DrawRect(0, 1032, 1920, 48, Paint(SKColors.Black)));

        StringAssert.StartsWith(screen.WrongWith(SKColors.Teal), "the bottom edge is #000000");
    }

    [TestMethod]
    public void Screen_WithAOnePixelGapDownOneSide_IsNotFilled()
    {
        using DesktopScreenshot screen = Screen(canvas => canvas.DrawRect(1919, 0, 1, 1080, Paint(SKColors.White)));

        StringAssert.Contains(screen.WrongWith(SKColors.Teal), "is #FFFFFF at 1919,0");
    }

    // How big a scene's title is before showPlayer.js has fitted it to the screen.
    [TestMethod]
    public void Screen_WithWordsTooSmallToRead_SaysSo()
    {
        using DesktopScreenshot screen = Screen(canvas => canvas.DrawRect(890, 755, 140, 50, Paint(SKColors.White)));

        Assert.AreEqual("its words are missing or tiny", screen.WrongWith(SKColors.Teal));
    }

    [TestMethod]
    public void Screen_WithSomethingElseInsideTheRightEdges_SaysSo()
    {
        using DesktopScreenshot screen = Screen(canvas => canvas.DrawRect(160, 90, 1600, 900, Paint(SKColors.White)));

        Assert.AreEqual("only 31% of it is #008080", screen.WrongWith(SKColors.Teal));
    }

    [TestMethod]
    public async Task Cable_Unplugged_GoesQuietThenCarriesOnWhenPluggedBackIn()
    {
        using TcpListener server = StartEchoServer();
        await using NetworkCable cable = NetworkCable.To(PortOf(server));
        using TcpClient kiosk = await ConnectAsync(cable);

        Assert.AreEqual("before", await SayAsync(kiosk, "before"));

        cable.Unplug();
        Task<string> held = SayAsync(kiosk, "during");
        await Task.Delay(500, TestContext.CancellationToken);
        Assert.IsFalse(held.IsCompleted, "Nothing should get through while the cable is out");

        cable.PlugIn();
        Assert.AreEqual("during", await held);
    }

    [TestMethod]
    public async Task Cable_Unplugged_LeavesANewConnectionUnansweredUntilPluggedBackIn()
    {
        using TcpListener server = StartEchoServer();
        await using NetworkCable cable = NetworkCable.To(PortOf(server));

        cable.Unplug();
        using TcpClient kiosk = await ConnectAsync(cable);
        Task<string> held = SayAsync(kiosk, "hello");
        await Task.Delay(500, TestContext.CancellationToken);
        Assert.IsFalse(held.IsCompleted);

        cable.PlugIn();
        Assert.AreEqual("hello", await held);
    }

    [TestMethod]
    public async Task Cable_Cut_DropsConnectionsAndTurnsNewOnesAwayUntilPluggedBackIn()
    {
        using TcpListener server = StartEchoServer();
        await using NetworkCable cable = NetworkCable.To(PortOf(server));
        using TcpClient open = await ConnectAsync(cable);
        Assert.AreEqual("before", await SayAsync(open, "before"));

        cable.Cut();
        await AssertCutOffAsync(open);

        using TcpClient turnedAway = await ConnectAsync(cable);
        await AssertCutOffAsync(turnedAway);

        cable.PlugIn();
        using TcpClient again = await ConnectAsync(cable);
        Assert.AreEqual("after", await SayAsync(again, "after"));
    }

    [TestMethod]
    public async Task Log_WaitsForALineThatComesLater_AndCanIgnoreEarlierOnes()
    {
        using LineLog log = NewLog();
        log.Add("Offline: the server is back");
        int soFar = log.Count;

        Task<string> next = log.WaitForAsync("Offline:", TimeSpan.FromSeconds(10), soFar);
        Assert.IsFalse(next.IsCompleted);
        log.Add("Offline: no server for 10 seconds");

        Assert.AreEqual("Offline: no server for 10 seconds", await next);
    }

    [TestMethod]
    public async Task Log_ProgramClosesWhileWaiting_FailsAtOnceAndSaysWhatItLastPrinted()
    {
        using LineLog log = NewLog();
        Task<string> waiting = log.WaitForAsync("Pairing code", TimeSpan.FromMinutes(5));

        log.Add("Fatal startup error: something broke");
        log.End("The kiosk app closed (exit code 1)");

        VirtualKioskException failure = await Assert.ThrowsExactlyAsync<VirtualKioskException>(() => waiting);
        StringAssert.Contains(failure.Message, "exit code 1");
        StringAssert.Contains(failure.Message, "something broke");
    }

    [TestMethod]
    public void AChangedWordIsADifference_AndTheSamePictureIsNot()
    {
        using DesktopScreenshot plain = Screen(_ => { });
        using DesktopScreenshot same = Screen(_ => { });
        using DesktopScreenshot word = Screen(canvas => canvas.DrawRect(SKRect.Create(200, 200, 90, 20), Paint(SKColors.White)));

        Assert.AreEqual(0, plain.ShareDifferentFrom(same));
        Assert.AreEqual(90 * 20 / (1920d * 1080), word.ShareDifferentFrom(plain), 1e-9);
    }

    private static IEnumerable<float> Tone(int frequency, double seconds, double loudness = 0.25) =>
        Enumerable.Range(0, (int)(seconds * SampleRate)).Select(i => (float)(loudness * Math.Sin(2 * Math.PI * frequency * i / SampleRate)));

    private static IEnumerable<float> Silence(double seconds) => Enumerable.Repeat(0f, (int)(seconds * SampleRate));

    private static DesktopScreenshot Screen(Action<SKCanvas> drawOver)
    {
        SKBitmap bitmap = new(1920, 1080);
        using SKCanvas canvas = new(bitmap);
        canvas.Clear(SKColors.Teal);
        drawOver(canvas);
        return new DesktopScreenshot(bitmap);
    }

    private static SKPaint Paint(SKColor colour) => new() { Color = colour, IsAntialias = false };

    private static LineLog NewLog() => new(Path.Combine(Path.GetTempPath(), $"virtual-kiosk-{Guid.NewGuid():N}.log"));

    private static TcpListener StartEchoServer()
    {
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();

        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client = await listener.AcceptTcpClientAsync();
                _ = client.GetStream().CopyToAsync(client.GetStream()).ContinueWith(_ => client.Dispose(), TaskScheduler.Default);
            }
        });

        return listener;
    }

    private static int PortOf(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    private static async Task<TcpClient> ConnectAsync(NetworkCable cable)
    {
        TcpClient client = new();
        await client.ConnectAsync(IPAddress.Loopback, cable.Port);
        return client;
    }

    private static async Task<string> SayAsync(TcpClient client, string text)
    {
        byte[] said = System.Text.Encoding.UTF8.GetBytes(text);
        await client.GetStream().WriteAsync(said);

        byte[] heard = new byte[said.Length];
        await client.GetStream().ReadExactlyAsync(heard);
        return System.Text.Encoding.UTF8.GetString(heard);
    }

    private static async Task AssertCutOffAsync(TcpClient client)
    {
        Task<string> reply = SayAsync(client, "anyone there?");
        await Task.WhenAny(reply, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.IsTrue(reply.IsFaulted, "The connection should have been cut");
        Assert.IsInstanceOfType<IOException>(reply.Exception!.InnerException);
    }
}
