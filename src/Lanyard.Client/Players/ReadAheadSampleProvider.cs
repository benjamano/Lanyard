using Lanyard.Shared.Audio;
using Microsoft.Extensions.Logging;
using NAudio.Wave;

/// <summary>
/// A song file as samples, decoded ahead of time (see <see cref="ReadAheadMusic"/>). First in the
/// chain, so the equaliser, volume and ducking still work on what the sound card is about to play.
/// </summary>
public sealed class ReadAheadSampleProvider : ISampleProvider, IDisposable
{
    private static readonly TimeSpan LogInterval = TimeSpan.FromSeconds(30);

    private readonly ReadAheadMusic _music;
    private readonly ILogger _logger;
    private long _lastLogged = -(long)LogInterval.TotalMilliseconds;

    /// <summary>Takes over <paramref name="reader"/>, which nothing else may use from here on.</summary>
    public ReadAheadSampleProvider(MediaFoundationReader reader, ILogger logger)
    {
        _logger = logger;

        try
        {
            ISampleProvider samples = reader.ToSampleProvider();
            WaveFormat = samples.WaveFormat;
            TotalTime = reader.TotalTime;
            _music = new ReadAheadMusic(new DecodedFile(reader, samples), slowDecode: OnSlowDecode);
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    public WaveFormat WaveFormat { get; }

    /// <summary>An estimate, for some files.</summary>
    public TimeSpan TotalTime { get; }

    /// <summary>How far into the song the sound card has been given.</summary>
    public TimeSpan Position => _music.Position;

    public bool PlayedToTheEnd => _music.PlayedToTheEnd;

    /// <summary>How long the last read waited for the decoder.</summary>
    public TimeSpan LastWait { get; private set; }

    public TimeSpan HeardPosition(TimeSpan queued) => _music.HeardPosition(queued);

    public int Read(float[] buffer, int offset, int count)
    {
        int read = _music.Read(buffer, offset, count, out TimeSpan waited);
        LastWait = waited;

        return read;
    }

    public void Seek(TimeSpan position) => _music.Seek(position);

    public void Dispose() => _music.Dispose();

    private void OnSlowDecode(TimeSpan took, TimeSpan ready)
    {
        // Not one line per piece while the disk is struggling.
        if (Environment.TickCount64 - _lastLogged < LogInterval.TotalMilliseconds)
        {
            return;
        }

        _lastLogged = Environment.TickCount64;
        _logger.LogInformation(
            "MusicPlayer: Decoding the song held up for {TookMs}ms, with {ReadyMs}ms of music still ready",
            Math.Round(took.TotalMilliseconds), Math.Round(ready.TotalMilliseconds));
    }

    private sealed class DecodedFile(MediaFoundationReader reader, ISampleProvider samples) : IDecodedSong
    {
        public int SampleRate => samples.WaveFormat.SampleRate;

        public int Channels => samples.WaveFormat.Channels;

        public int Read(float[] buffer, int offset, int count) => samples.Read(buffer, offset, count);

        public void Seek(TimeSpan position) => reader.CurrentTime = position;

        public void Dispose() => reader.Dispose();
    }
}
