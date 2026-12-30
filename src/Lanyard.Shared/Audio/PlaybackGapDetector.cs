namespace Lanyard.Shared.Audio;

/// <summary>
/// Works out when music ran dry: the sound card had played everything it was given before the next
/// piece of audio was ready, which people hear as a skip or stutter.
/// </summary>
/// <remarks>
/// Every piece handed over adds its own length to when the audio runs out. Times come from the
/// caller, so any steadily increasing clock works. Safe to call from several threads.
/// The sound card's own clock drifts slightly from the caller's, so a track of an hour or so can
/// report a gap nobody heard.
/// </remarks>
public sealed class PlaybackGapDetector
{
    // Scheduling jitter smaller than this isn't worth reporting.
    private static readonly TimeSpan Tolerance = TimeSpan.FromMilliseconds(20);

    private readonly object _lock = new();
    private TimeSpan? _runsOutAt;
    private TimeSpan? _pausedAt;

    /// <summary>Playback is starting from stopped, so nothing is queued.</summary>
    public void Start()
    {
        lock (_lock)
        {
            _runsOutAt = null;
            _pausedAt = null;
        }
    }

    public void Pause(TimeSpan now)
    {
        lock (_lock)
        {
            _pausedAt ??= now;
        }
    }

    /// <summary>What was queued at the pause is still queued, so it runs out that much later.</summary>
    public void Resume(TimeSpan now)
    {
        lock (_lock)
        {
            if (_pausedAt is TimeSpan pausedAt)
            {
                _runsOutAt += now - pausedAt;
                _pausedAt = null;
            }
        }
    }

    /// <summary>How much of what was handed over has yet to be heard.</summary>
    public TimeSpan Queued(TimeSpan now)
    {
        lock (_lock)
        {
            TimeSpan left = (_runsOutAt ?? TimeSpan.Zero) - (_pausedAt ?? now);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    /// <summary>Records a piece of audio being handed over. Returns how long the music was silent before it, or zero.</summary>
    public TimeSpan AudioReady(TimeSpan now, TimeSpan length)
    {
        lock (_lock)
        {
            TimeSpan at = _pausedAt ?? now;
            TimeSpan runsOutAt = _runsOutAt ?? at;
            TimeSpan gap = at - runsOutAt;

            _runsOutAt = (gap > TimeSpan.Zero ? at : runsOutAt) + length;

            return gap > Tolerance ? gap : TimeSpan.Zero;
        }
    }
}
