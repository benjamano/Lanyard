using Lanyard.Shared.Audio;
using Microsoft.Extensions.Logging;
using NAudio.Wave;
using System.Diagnostics;

/// <summary>
/// The last step before the sound card. Keeps the thread that feeds it ahead of the PC's other work
/// (video capture, projection windows), and logs when the music ran dry anyway.
/// </summary>
public sealed class PlaybackMonitorSampleProvider(ISampleProvider source, ILogger logger) : ISampleProvider
{
    private static readonly TimeSpan LogInterval = TimeSpan.FromSeconds(30);

    private readonly PlaybackGapDetector _gaps = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    // Guards the totals below: a song can be stopped while the playback thread is still reading.
    private readonly object _lock = new();
    private TimeSpan? _lastLogged;
    private int _gapCount;
    private TimeSpan _gapTotal;
    private TimeSpan _slowestLateRead;

    public WaveFormat WaveFormat => source.WaveFormat;

    public void Start() => _gaps.Start();

    public void Pause() => _gaps.Pause(_clock.Elapsed);

    public void Resume() => _gaps.Resume(_clock.Elapsed);

    public int Read(float[] buffer, int offset, int count)
    {
        // WaveOutEvent reads on a thread pool thread it keeps for the whole song. .NET puts the
        // priority back to normal when that thread returns to the pool.
        if (Thread.CurrentThread.Priority != ThreadPriority.Highest)
        {
            Thread.CurrentThread.Priority = ThreadPriority.Highest;
        }

        TimeSpan started = _clock.Elapsed;
        int read = source.Read(buffer, offset, count);

        if (read > 0)
        {
            TimeSpan now = _clock.Elapsed;
            TimeSpan length = TimeSpan.FromSeconds((double)read / (WaveFormat.SampleRate * Math.Max(1, WaveFormat.Channels)));

            Report(now, now - started, _gaps.AudioReady(now, length));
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

    private void Report(TimeSpan now, TimeSpan readTime, TimeSpan gap)
    {
        if (gap <= TimeSpan.Zero)
        {
            return;
        }

        lock (_lock)
        {
            _gapCount++;
            _gapTotal += gap;
            _slowestLateRead = readTime > _slowestLateRead ? readTime : _slowestLateRead;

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

        // A slow read points at the song file or decoding; a quick one means the PC was too busy
        // to run this thread in time.
        logger.LogWarning(
            "MusicPlayer: Music ran dry {GapCount} time(s), {GapMs}ms in total. Slowest late read took {ReadMs}ms",
            _gapCount, Math.Round(_gapTotal.TotalMilliseconds), Math.Round(_slowestLateRead.TotalMilliseconds));

        _gapCount = 0;
        _gapTotal = TimeSpan.Zero;
        _slowestLateRead = TimeSpan.Zero;
    }
}
