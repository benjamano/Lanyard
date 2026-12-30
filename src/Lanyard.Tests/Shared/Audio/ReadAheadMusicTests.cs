using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Lanyard.Shared.Audio;

namespace Lanyard.Tests.Shared.Audio;

[TestClass]
public class ReadAheadMusicTests
{
    private const int SampleRate = 1000;
    private const int Channels = 2;
    private static readonly TimeSpan Plenty = TimeSpan.FromSeconds(20);

    // Every sample is its own place in the song, so what was read says where it came from.
    private sealed class CountingSong(int seconds) : IDecodedSong
    {
        private readonly int _length = Samples(seconds);
        private int _next;

        public int SampleRate => ReadAheadMusicTests.SampleRate;
        public int Channels => ReadAheadMusicTests.Channels;
        public ManualResetEventSlim Answers { get; } = new(true);
        public Exception? Failure { get; set; }
        public volatile bool Disposed;

        public int Read(float[] buffer, int offset, int count)
        {
            Answers.Wait();

            if (Failure is not null)
            {
                throw Failure;
            }

            int read = Math.Min(count, _length - _next);

            for (int i = 0; i < read; i++)
            {
                buffer[offset + i] = _next++;
            }

            return read;
        }

        public void Seek(TimeSpan position) => _next = (int)(position.TotalSeconds * SampleRate) * Channels;

        public void Dispose() => Disposed = true;
    }

    private static int Samples(double seconds) => (int)(seconds * SampleRate) * Channels;

    private static float[] Read(ReadAheadMusic music, double seconds)
    {
        float[] buffer = new float[Samples(seconds)];
        int read = Task.Run(() => music.Read(buffer, 0, buffer.Length, out _)).WaitAsync(Plenty).GetAwaiter().GetResult();
        return buffer[..read];
    }

    private static void AssertFrom(double seconds, float[] heard)
    {
        int start = Samples(seconds);

        for (int i = 0; i < heard.Length; i++)
        {
            Assert.AreEqual(start + i, heard[i], $"sample {i}");
        }
    }

    private static void Until(Func<bool> condition) =>
        Assert.IsTrue(SpinWait.SpinUntil(condition, Plenty), "It never happened.");

    [TestMethod]
    public void WholeSong_ComesOutInOrder_ThenEnds()
    {
        using ReadAheadMusic music = new(new CountingSong(seconds: 7));
        List<float> heard = [];

        // The sound card asks for 60ms at a time.
        for (float[] piece = Read(music, 0.06); piece.Length > 0; piece = Read(music, 0.06))
        {
            Assert.IsTrue(piece.Length == Samples(0.06) || heard.Count + piece.Length == Samples(7), "A short read stops the music.");
            heard.AddRange(piece);
        }

        Assert.AreEqual(Samples(7), heard.Count);
        AssertFrom(0, [.. heard]);
        Assert.IsTrue(music.PlayedToTheEnd);
    }

    // NAudio's buffer is a byte array that it passes off as a float array, which Array.Copy refuses.
    [TestMethod]
    public void SoundCardBufferFromNAudio_CanBeFilled()
    {
        using ReadAheadMusic music = new(new CountingSong(seconds: 2));
        byte[] bytes = new byte[Samples(1) * sizeof(float)];
        float[] buffer = Unsafe.As<byte[], float[]>(ref bytes);

        int read = music.Read(buffer, 0, Samples(1), out _);

        Assert.AreEqual(Samples(1), read);
        CollectionAssert.AreEqual(Enumerable.Range(0, read).Select(x => (float)x).ToArray(), MemoryMarshal.Cast<byte, float>(bytes).ToArray());
    }

    // What was heard on 30 December: the decoder took 337ms, with 240ms given to the sound card.
    [TestMethod]
    public void DecoderThatStops_IsNotHeardWhileMusicIsReady()
    {
        CountingSong song = new(seconds: 60);
        using ReadAheadMusic music = new(song);
        Until(() => music.Ready >= TimeSpan.FromSeconds(4.9));
        song.Answers.Reset();

        float[] buffer = new float[Samples(4.5)];
        int read = Task.Run(() => music.Read(buffer, 0, buffer.Length, out TimeSpan waited)).WaitAsync(Plenty).GetAwaiter().GetResult();

        Assert.AreEqual(buffer.Length, read);
        AssertFrom(0, buffer);
        song.Answers.Set();
        AssertFrom(4.5, Read(music, 2));
    }

    [TestMethod]
    public void OnlyDecodesSoFarAhead()
    {
        using ReadAheadMusic music = new(new CountingSong(seconds: 600));
        Until(() => music.Ready >= TimeSpan.FromSeconds(4.9));
        Thread.Sleep(50);

        Assert.IsTrue(music.Ready <= ReadAheadMusic.DefaultAhead, $"{music.Ready} ready");
    }

    [TestMethod]
    public void Position_IsWhatIsHeard_NotWhatIsDecoded()
    {
        using ReadAheadMusic music = new(new CountingSong(seconds: 60));
        Until(() => music.Ready >= TimeSpan.FromSeconds(4.9));
        Assert.AreEqual(TimeSpan.Zero, music.Position);

        Read(music, 1);
        Assert.AreEqual(TimeSpan.FromSeconds(1), music.Position);
        Assert.AreEqual(TimeSpan.FromSeconds(0.7), music.HeardPosition(queued: TimeSpan.FromSeconds(0.3)));

        music.Seek(TimeSpan.FromSeconds(30));
        Assert.AreEqual(TimeSpan.FromSeconds(30), music.Position);
        Assert.AreEqual(TimeSpan.FromSeconds(30), music.HeardPosition(queued: TimeSpan.FromSeconds(0.3)));
    }

    [TestMethod]
    public void Seek_ThrowsAwayWhatWasDecoded()
    {
        using ReadAheadMusic music = new(new CountingSong(seconds: 60));
        AssertFrom(0, Read(music, 1.03));

        music.Seek(TimeSpan.FromSeconds(40));
        AssertFrom(40, Read(music, 6));

        music.Seek(TimeSpan.FromSeconds(10));
        AssertFrom(10, Read(music, 6));
    }

    [TestMethod]
    public void SeekWhileDecoding_DropsThatPieceToo()
    {
        CountingSong song = new(seconds: 60);
        song.Answers.Reset();
        using ReadAheadMusic music = new(song);
        Thread.Sleep(20);

        music.Seek(TimeSpan.FromSeconds(20));
        song.Answers.Set();

        AssertFrom(20, Read(music, 6));
    }

    // Two threads at it for real: nothing from before a seek may come out after it.
    [TestMethod]
    public void SeeksWhilePlaying_NeverMixPlaces()
    {
        using ReadAheadMusic music = new(new CountingSong(seconds: 600), TimeSpan.FromMilliseconds(300));
        using CancellationTokenSource stop = new();
        Task playing = Task.Run(() =>
        {
            float[] buffer = new float[Samples(0.06)];

            while (!stop.IsCancellationRequested)
            {
                music.Read(buffer, 0, buffer.Length, out _);
            }
        });

        for (int i = 1; i <= 300; i++)
        {
            music.Seek(TimeSpan.FromSeconds(i));
            Thread.Yield();
        }

        stop.Cancel();
        playing.WaitAsync(Plenty).GetAwaiter().GetResult();

        TimeSpan position = music.Position;
        AssertFrom(position.TotalSeconds, Read(music, 1));
    }

    [TestMethod]
    public void EndedSong_PlaysAgainAfterASeek()
    {
        using ReadAheadMusic music = new(new CountingSong(seconds: 1));
        Assert.AreEqual(Samples(1), Read(music, 2).Length);
        Assert.IsTrue(music.PlayedToTheEnd);

        music.Seek(TimeSpan.Zero);
        Assert.IsFalse(music.PlayedToTheEnd);
        Assert.AreEqual(Samples(1), Read(music, 2).Length);
    }

    [TestMethod]
    public void SongThatCannotBeDecoded_SaysSo_AfterWhatWasReady()
    {
        CountingSong song = new(seconds: 60);
        using ReadAheadMusic music = new(song, TimeSpan.FromSeconds(1));
        Until(() => music.Ready >= TimeSpan.FromSeconds(1));
        song.Failure = new InvalidDataException("bad frame");

        AssertFrom(0, Read(music, 1));
        SongDecodingException thrown = Assert.ThrowsExactly<SongDecodingException>(() => Read(music, 1));
        StringAssert.Contains(thrown.Message, "bad frame");
        Assert.IsFalse(music.PlayedToTheEnd);
    }

    // The network dropping for a moment used to leave Play silent until somebody skipped the song.
    [TestMethod]
    public void SongThatCouldNotBeDecoded_IsTriedAgain_WhenReadAgain()
    {
        CountingSong song = new(seconds: 7) { Failure = new IOException("connection lost") };
        using ReadAheadMusic music = new(song);

        Assert.ThrowsExactly<SongDecodingException>(() => Read(music, 1));

        song.Failure = null;
        AssertFrom(0, Read(music, 1));
    }

    // Stop and skip let go of the song while the sound card may be waiting for the next piece.
    [TestMethod]
    public void Dispose_WakesTheSoundCard_EvenIfTheDecoderIsStuck()
    {
        CountingSong song = new(seconds: 60);
        song.Answers.Reset();
        ReadAheadMusic music = new(song);
        Task<int> waiting = Task.Run(() => music.Read(new float[100], 0, 100, out _));
        Thread.Sleep(20);

        music.Dispose();
        Assert.AreEqual(0, waiting.WaitAsync(Plenty).GetAwaiter().GetResult());
        Assert.IsFalse(song.Disposed, "Not while the decoder is still using it.");

        song.Answers.Set();
        Until(() => song.Disposed);
    }

    [TestMethod]
    public void SlowDecode_IsReported_WithHowMuchWasLeft()
    {
        CountingSong song = new(seconds: 60);
        List<(TimeSpan Took, TimeSpan Left)> slow = [];
        using ReadAheadMusic music = new(song, slowDecode: (took, left) =>
        {
            lock (slow)
            {
                slow.Add((took, left));
            }
        });
        Until(() => music.Ready >= TimeSpan.FromSeconds(4.9));

        song.Answers.Reset();
        Read(music, 1);
        Thread.Sleep(ReadAheadMusic.SlowDecode + TimeSpan.FromMilliseconds(50));
        song.Answers.Set();

        Until(() =>
        {
            lock (slow)
            {
                return slow.Count == 1;
            }
        });
        Assert.IsTrue(slow[0].Took >= ReadAheadMusic.SlowDecode);
        Assert.IsTrue(slow[0].Left >= TimeSpan.FromSeconds(3), $"{slow[0].Left} left");
    }

    [TestMethod]
    public void TimeSpentWaitingForTheDecoder_IsReported()
    {
        CountingSong song = new(seconds: 60);
        song.Answers.Reset();
        using ReadAheadMusic music = new(song);

        // Timed from when it's really reading: on a busy PC a task can be slow to start.
        using ManualResetEventSlim started = new(false);
        Task<TimeSpan> reading = Task.Factory.StartNew(() =>
        {
            started.Set();
            music.Read(new float[100], 0, 100, out TimeSpan waited);
            return waited;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.IsTrue(started.Wait(Plenty));
        Thread.Sleep(150);
        song.Answers.Set();

        Assert.IsTrue(reading.WaitAsync(Plenty).GetAwaiter().GetResult() >= TimeSpan.FromMilliseconds(80));
    }
}
