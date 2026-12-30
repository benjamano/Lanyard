using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.MediaFoundation;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Lanyard.Tests.VirtualKiosk;

// Records what Windows sends to the speakers, whichever program played it. So it hears what the
// room would, not what the kiosk believes it's playing.
internal sealed class SoundRecorder : IDisposable
{
    // Windows throws away what doesn't fit while this is held up, which leaves a song short with no gap
    // to show for it. A busy PC held it up for a third of a second, and NAudio's own recorder has a
    // tenth of a second to spare.
    private static readonly TimeSpan BufferLength = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan ReadEvery = TimeSpan.FromMilliseconds(50);

    private readonly AudioClient _client;
    private readonly WasapiOut _silence = new(AudioClientShareMode.Shared, 100);
    private readonly Thread _reader;
    private readonly List<float> _samples = [];
    private volatile bool _stopping;
    private Exception? _failure;
    private long? _next;
    private long _lost;

    /// <summary>Called before each read. For the recorder's own tests, to hold it up.</summary>
    internal Action? BeforeReading { get; set; }

    private SoundRecorder()
    {
        _client = WasapiLoopbackCapture.GetDefaultLoopbackCaptureDevice().AudioClient;
        _reader = new Thread(Read) { IsBackground = true, Name = "Sound recorder" };
    }

    public static SoundRecorder Start()
    {
        SoundRecorder? recorder = null;

        try
        {
            recorder = new SoundRecorder();
            recorder._client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.Loopback, BufferLength.Ticks, 0, recorder._client.MixFormat, Guid.Empty);

            // Windows records nothing at all while nothing is playing, which would close up the very
            // gaps being looked for. Playing silence underneath keeps the recording running.
            recorder._silence.Init(new SilenceProvider(recorder._client.MixFormat));
            recorder._silence.Play();
            recorder._client.Start();
            recorder._reader.Start();

            return recorder;
        }
        catch (Exception ex)
        {
            recorder?.Dispose();
            throw new VirtualKioskException($"Couldn't record the sound card ({ex.Message}). The virtual kiosk needs one; on GitHub, prepare-pc.ps1 adds one.");
        }
    }

    public SoundRecording Stop(string? saveTo = null)
    {
        StopReading();

        if (_failure is not null)
        {
            throw new VirtualKioskException($"The sound recording stopped part of the way through: {_failure.Message}");
        }

        int sampleRate = _client.MixFormat.SampleRate;
        float[] samples = [.. _samples];

        if (saveTo is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(saveTo)!);
            using WaveFileWriter file = new(saveTo, new WaveFormat(sampleRate, 16, 1));
            file.WriteSamples(samples, 0, samples.Length);
        }

        return new SoundRecording(samples, sampleRate, TimeSpan.FromSeconds((double)_lost / sampleRate));
    }

    public void Dispose()
    {
        StopReading();
        _client.Dispose();
        _silence.Dispose();
    }

    private void StopReading()
    {
        _stopping = true;

        if (_reader.IsAlive)
        {
            _reader.Join();
            _client.Stop();
            _silence.Stop();
        }
    }

    private void Read()
    {
        try
        {
            AudioCaptureClient capture = _client.AudioCaptureClient;

            // Once more after being told to stop, for what has come in since.
            for (bool last = false; !last;)
            {
                last = _stopping;
                BeforeReading?.Invoke();
                ReadWhatsThere(capture);
                Thread.Sleep(ReadEvery);
            }
        }
        catch (Exception ex)
        {
            _failure = ex;
        }
    }

    // Windows mixes in 32-bit floats. One channel is enough: the test songs are the same in both.
    private void ReadWhatsThere(AudioCaptureClient capture)
    {
        int channels = _client.MixFormat.Channels;

        while (capture.GetNextPacketSize() > 0)
        {
            IntPtr buffer = capture.GetBuffer(out int frames, out AudioClientBufferFlags flags, out long position, out _);
            float[] interleaved = new float[frames * channels];

            if (!flags.HasFlag(AudioClientBufferFlags.Silent))
            {
                Marshal.Copy(buffer, interleaved, 0, interleaved.Length);
            }

            capture.ReleaseBuffer(frames);

            for (int i = 0; i < interleaved.Length; i += channels)
            {
                _samples.Add(interleaved[i]);
            }

            // Windows counts what has gone by, read or not.
            _lost += Math.Max(0, position - (_next ?? position));
            _next = position + frames;
        }
    }
}

// Songs made for the test: one steady tone each, so a recording of them says which was playing.
internal static class TestSongs
{
    // A fifth apart, and both a whole number of cycles in SoundRecording's 50 ms window.
    public const int LowTone = 440;
    public const int HighTone = 660;

    // Always a second long, whatever the others are.
    public const int Jingle = 880;

    // Not tones: files that aren't songs at all, as a bad upload or a failing disk leaves behind.
    public const int Damaged = -1;
    public const int AlsoDamaged = -2;
    public const int DamagedToo = -3;

    public static string Create(string folder, int tone, TimeSpan length)
    {
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, $"tone-{tone}.mp3");

        if (tone < 0)
        {
            File.WriteAllText(path, string.Concat(Enumerable.Repeat("This isn't a song. ", 5000)));
            return path;
        }

        SignalGenerator generator = new(48000, 2) { Type = SignalGeneratorType.Sin, Frequency = tone, Gain = 0.25 };

        // Windows' own MP3 encoder, so nothing extra has to be installed or kept in the repository.
        MediaFoundationApi.Startup();
        MediaFoundationEncoder.EncodeToMp3(generator.Take(tone == Jingle ? TimeSpan.FromSeconds(1) : length).ToWaveProvider16(), path, 192000);

        return path;
    }
}
