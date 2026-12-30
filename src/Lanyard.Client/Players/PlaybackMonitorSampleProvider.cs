using Lanyard.Shared.Audio;
using Microsoft.Extensions.Logging;
using NAudio.Wave;
using System.Diagnostics;

/// <summary>
/// The last step before the sound card. Keeps the thread that feeds it ahead of the PC's other work
/// (video capture, projection windows), and logs when the music ran dry anyway.
/// </summary>
/// <param name="lastWait">How long the last read waited for the song to be decoded.</param>
public sealed class PlaybackMonitorSampleProvider(ISampleProvider source, Func<TimeSpan> lastWait, ILogger logger) : ISampleProvider
{
    private static readonly TimeSpan LogInterval = TimeSpan.FromSeconds(30);

    private readonly PlaybackGapDetector _gaps = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    // Guards the totals below: a song can be stopped while the playback thread is still reading.
    private readonly object _lock = new();
    private TimeSpan? _lastLogged;
    private int _gapCount;
    private TimeSpan _gapTotal;
    private TimeSpan _gapFromDecoding;

    public WaveFormat WaveFormat => source.WaveFormat;

    public void Start() => _gaps.Start();

    public void Pause() => _gaps.Pause(_clock.Elapsed);

    public void Resume() => _gaps.Resume(_clock.Elapsed);

    /// <summary>How much of what the sound card has been given has yet to be heard.</summary>
    public TimeSpan Queued => _gaps.Queued(_clock.Elapsed);

    public int Read(float[] buffer, int offset, int count)
    {
        // WaveOutEvent reads on a thread pool thread it keeps for the whole song. .NET puts the
        // priority back to normal when that thread returns to the pool.
        if (Thread.CurrentThread.Priority != ThreadPriority.Highest)
        {
            Thread.CurrentThread.Priority = ThreadPriority.Highest;
        }

        // Windows then runs this thread ahead of every ordinary program's, not only this app's.
        // MusicPlayer gives it back when the song stops.
        AudioThreadPriority.Raise(logger);

        int read = source.Read(buffer, offset, count);

        if (read > 0)
        {
            TimeSpan now = _clock.Elapsed;
            TimeSpan length = TimeSpan.FromSeconds((double)read / (WaveFormat.SampleRate * Math.Max(1, WaveFormat.Channels)));

            Report(now, _gaps.AudioReady(now, length));
        }
        else
        {
            LogPending();
        }

        return read;
    }

    /// <summary>Logs any skips still waiting for the next log, because this song is ending.</summary>
    public void LogPending()
    {
        lock (_lock)
        {
            LogLocked();
        }
    }

    private void Report(TimeSpan now, TimeSpan gap)
    {
        if (gap <= TimeSpan.Zero)
        {
            return;
        }

        lock (_lock)
        {
            _gapCount++;
            _gapTotal += gap;
            TimeSpan waited = lastWait();
            _gapFromDecoding += waited < gap ? waited : gap;

            if (_lastLogged is null || now - _lastLogged >= LogInterval)
            {
                LogLocked();
                _lastLogged = now;
            }
        }
    }

    private void LogLocked()
    {
        if (_gapCount == 0)
        {
            return;
        }

        // The two add up to the total. Decoding is the song file or the decoder; the rest is the PC
        // not running this thread in time.
        logger.LogWarning(
            "MusicPlayer: Music ran dry {GapCount} time(s), {GapMs}ms in total: {DecodeMs}ms waiting for the song to be decoded, {FeedMs}ms because the sound card was fed late",
            _gapCount, Math.Round(_gapTotal.TotalMilliseconds), Math.Round(_gapFromDecoding.TotalMilliseconds),
            Math.Round((_gapTotal - _gapFromDecoding).TotalMilliseconds));

        _gapCount = 0;
        _gapTotal = TimeSpan.Zero;
        _gapFromDecoding = TimeSpan.Zero;
    }
}
