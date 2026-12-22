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
    private readonly WasapiLoopbackCapture _capture = new();
    private readonly WasapiOut _silence = new(AudioClientShareMode.Shared, 100);
    private readonly List<float> _samples = [];
    private readonly object _lock = new();

    private SoundRecorder()
    {
    }

    public static SoundRecorder Start()
    {
        SoundRecorder recorder = new();

        try
        {
            // Windows records nothing at all while nothing is playing, which would close up the very
            // gaps being looked for. Playing silence underneath keeps the recording running.
            recorder._silence.Init(new SilenceProvider(recorder._capture.WaveFormat));
            recorder._silence.Play();

            recorder._capture.DataAvailable += recorder.OnData;
            recorder._capture.StartRecording();

            return recorder;
        }
        catch (Exception ex)
        {
            recorder.Dispose();
            throw new VirtualKioskException($"Couldn't record the sound card ({ex.Message}). The virtual kiosk needs one; on GitHub, setup-sound-card.ps1 adds it.");
        }
    }

    public SoundRecording Stop(string? saveTo = null)
    {
        using ManualResetEventSlim stopped = new();
        _capture.RecordingStopped += (_, _) => stopped.Set();
        _capture.StopRecording();
        stopped.Wait(TimeSpan.FromSeconds(5));
        _silence.Stop();

        float[] samples;

        lock (_lock)
        {
            samples = [.. _samples];
        }

        int sampleRate = _capture.WaveFormat.SampleRate;

        if (saveTo is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(saveTo)!);
            using WaveFileWriter file = new(saveTo, new WaveFormat(sampleRate, 16, 1));
            file.WriteSamples(samples, 0, samples.Length);
        }

        return new SoundRecording(samples, sampleRate);
    }

    public void Dispose()
    {
        _capture.Dispose();
        _silence.Dispose();
    }

    // Windows mixes in 32-bit floats. One channel is enough: the test songs are the same in both.
    private void OnData(object? sender, WaveInEventArgs e)
    {
        int channels = _capture.WaveFormat.Channels;
        ReadOnlySpan<float> interleaved = MemoryMarshal.Cast<byte, float>(e.Buffer.AsSpan(0, e.BytesRecorded));

        lock (_lock)
        {
            for (int i = 0; i < interleaved.Length; i += channels)
            {
                _samples.Add(interleaved[i]);
            }
        }
    }
}

// Songs made for the test: one steady tone each, so a recording of them says which was playing.
internal static class TestSongs
{
    // A fifth apart, and both a whole number of cycles in SoundRecording's 50 ms window.
    public const int LowTone = 440;
    public const int HighTone = 660;

    public static string Create(string folder, int tone, TimeSpan length)
    {
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, $"tone-{tone}.mp3");

        SignalGenerator generator = new(48000, 2) { Type = SignalGeneratorType.Sin, Frequency = tone, Gain = 0.25 };

        // Windows' own MP3 encoder, so nothing extra has to be installed or kept in the repository.
        MediaFoundationApi.Startup();
        MediaFoundationEncoder.EncodeToMp3(generator.Take(length).ToWaveProvider16(), path, 192000);

        return path;
    }
}
