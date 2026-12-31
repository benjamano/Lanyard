using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;

namespace Lanyard.Application.Services.LaserArena;

/// <summary>
/// The time left in a laser game, counted down between the box's reports. The box says the time about
/// every 5 seconds, and every score in between repeats the old figure, so only a changed figure moves
/// the clock. Reads no clock of its own and isn't thread-safe.
/// </summary>
/// <param name="ease">
/// Works off a difference of a second or two by running slightly fast or slow. Without it the clock holds
/// still when it's ahead and drops when it's behind.
/// </param>
public sealed class LaserGameClock(bool ease = false)
{
    /// <summary>A report this far out or less is only packet timing; any further and the time really changed.</summary>
    private const int Tolerance = 2;

    /// <summary>How much faster or slower than real time an eased clock may run.</summary>
    private const double EaseRate = 0.1;

    // The last time left the kiosk reported, and when that figure first arrived.
    private int _reportedSeconds;
    private DateTime _reportedUtc;

    // How far above that report the clock was when it arrived. Always 0 unless easing.
    private double _ahead;

    private int _shownSeconds = int.MaxValue;
    private GameStatus? _status;
    private DateTime _lastUpdateUtc;

    /// <summary>The figure last shown, or 0 if none has been.</summary>
    public int Shown => _shownSeconds == int.MaxValue ? 0 : _shownSeconds;

    /// <summary>Takes a kiosk's status, and works out for itself when a new game has begun.</summary>
    public void Follow(LaserGameStatusDTO status, DateTime receivedUtc)
    {
        // The end of one game and the start of the next can both be missed while the kiosk is away.
        bool missedAnEnd = receivedUtc - _lastUpdateUtc >= ArenaScreenDirector.StaleAfter && IsLaterThanShown(status.TimeRemainingSeconds, receivedUtc);

        if (status.Status == GameStatus.InGame)
        {
            if (_status != GameStatus.InGame || missedAnEnd)
            {
                Restart(status.TimeRemainingSeconds, receivedUtc);
            }
            else
            {
                Report(status.TimeRemainingSeconds, receivedUtc);
            }
        }

        _status = status.Status;
        _lastUpdateUtc = receivedUtc;
    }

    /// <summary>A new game: whatever was showing before doesn't matter.</summary>
    public void Restart(int seconds, DateTime nowUtc)
    {
        _reportedSeconds = seconds;
        _reportedUtc = nowUtc;
        _ahead = 0;
        _shownSeconds = int.MaxValue;
    }

    /// <summary>The time left in the game already being counted.</summary>
    public void Report(int seconds, DateTime nowUtc)
    {
        if (seconds == _reportedSeconds)
        {
            return;
        }

        if (IsLaterThanShown(seconds, nowUtc))
        {
            _shownSeconds = int.MaxValue;
            _ahead = 0;
        }
        else
        {
            _ahead = ease && SecondsLeft(nowUtc) - seconds <= Tolerance ? Math.Max(0, ExactlyLeft(nowUtc)) - seconds : 0;
        }

        _reportedSeconds = seconds;
        _reportedUtc = nowUtc;
    }

    /// <summary>Whether this much time left is too far above the clock to be packet timing.</summary>
    public bool IsLaterThanShown(int seconds, DateTime nowUtc) => seconds > SecondsLeft(nowUtc) + Tolerance;

    /// <summary>The figure to show now. It never goes up, except for a new game or a real change.</summary>
    public int Show(DateTime nowUtc) => _shownSeconds = SecondsLeft(nowUtc);

    private int SecondsLeft(DateTime nowUtc) =>
        Math.Min(Math.Max(0, (int)Math.Ceiling(ExactlyLeft(nowUtc))), _shownSeconds);

    private double ExactlyLeft(DateTime nowUtc)
    {
        double since = Math.Max(0, (nowUtc - _reportedUtc).TotalSeconds);

        return _reportedSeconds - since + Math.Sign(_ahead) * Math.Max(0, Math.Abs(_ahead) - since * EaseRate);
    }
}
