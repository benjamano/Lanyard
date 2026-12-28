using Lanyard.Infrastructure.Branding;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.LaserGame;

namespace Lanyard.Application.Services.LaserArena;

/// <summary>
/// Decides what the Arena screen shows: the live game, then the winner, the top three and the full
/// scores, then the Hall of Fame until the next game. Fed each status the kiosk sends and asked for a
/// view about once a second. It holds no timers and reads no clock, so every rule can be tested.
/// Not thread-safe: the widget calls it on its own circuit.
/// </summary>
public sealed class ArenaScreenDirector
{
    /// <summary>
    /// How long to wait after a game ends before naming the winner. The last scores can arrive just
    /// after the end does, and they can change the result.
    /// </summary>
    public static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan WinnerTime = TimeSpan.FromSeconds(6.5);
    public static readonly TimeSpan PodiumTime = TimeSpan.FromSeconds(8.5);
    public static readonly TimeSpan ScoresTime = TimeSpan.FromSeconds(8);

    /// <summary>How long the code to scan has the whole screen, before it moves beside the Hall of Fame.</summary>
    public static readonly TimeSpan CodeTime = TimeSpan.FromSeconds(60);

    /// <summary>The box reports the time about every 5 seconds, so this is three missed in a row.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(15);

    /// <summary>When to stop showing a game nobody is reporting on any more.</summary>
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromSeconds(75);

    private static readonly TimeSpan HallPageTime = TimeSpan.FromSeconds(9);
    private static readonly TimeSpan OtherPageTime = TimeSpan.FromSeconds(8);

    private LaserGameStatusDTO? _status;
    private bool _disconnected;
    private int _game;
    private int _total;
    private bool _timed;

    private DateTime? _endedUtc;
    private DateTime? _idleSinceUtc;
    private DateTime? _lastPlayedUtc;

    // The clock: the last time left the kiosk reported, and when that figure first arrived. Score
    // updates between two time reports repeat the old figure, so those mustn't restart it.
    private int _reportedSeconds;
    private DateTime _reportedUtc;
    private int _shownSeconds;

    /// <summary>
    /// Pass the director this one takes over from (the widget was pointed at another kiosk), so its
    /// games aren't numbered the same and the screen starts again.
    /// </summary>
    public ArenaScreenDirector(ArenaScreenDirector? before = null) => _game = before is null ? 0 : before._game + 1;

    /// <summary>
    /// Takes the kiosk's latest status. <paramref name="receivedUtc"/> is when it reached the server.
    /// </summary>
    public void Apply(LaserGameStatusDTO status, DateTime receivedUtc)
    {
        LaserGameStatusDTO? before = _status;
        bool wasPlaying = before?.Status == GameStatus.InGame && _endedUtc is null && !GivenUp(receivedUtc);

        // The end of one game and the start of the next can both be missed while the kiosk is away.
        bool missedAnEnd = (_disconnected || receivedUtc - _lastUpdateUtc >= StaleAfter)
            && _timed && status.TimeRemainingSeconds > SecondsLeft(receivedUtc) + 2;

        _status = status;
        _disconnected = false;
        _lastUpdateUtc = receivedUtc;

        switch (status.Status)
        {
            case GameStatus.InGame:
                if (before?.Status != GameStatus.InGame || missedAnEnd)
                {
                    _game++;
                    _total = 0;
                    _timed = false;
                    StartClock(status.TimeRemainingSeconds, receivedUtc);
                }
                else if (status.TimeRemainingSeconds != _reportedSeconds)
                {
                    SetClock(status.TimeRemainingSeconds, receivedUtc);
                }

                // Only from a game in progress: once it's over the kiosk clears the time left, and the length may be the next game's.
                _total = status.TotalTimeSeconds > 0 ? status.TotalTimeSeconds : _total;
                _timed |= status.TimeRemainingSeconds > 0;
                _lastPlayedUtc = receivedUtc;
                _endedUtc = null;
                _idleSinceUtc = null;
                break;

            case GameStatus.GetReady:
                _endedUtc = null;
                _idleSinceUtc = null;
                break;

            default:
                // Only a game this screen was showing has an ending to show. Opening the screen after
                // a game, or a kiosk reconnecting with an empty board, goes straight to the Hall of Fame.
                if (wasPlaying)
                {
                    _endedUtc = status.PlayerScores.Count > 0 ? receivedUtc : null;
                }

                break;
        }
    }

    private DateTime _lastUpdateUtc;

    /// <summary>The kiosk has gone: what it last sent stays up as out of date, then is dropped.</summary>
    public void Disconnect() => _disconnected = true;

    private void StartClock(int seconds, DateTime nowUtc)
    {
        _reportedSeconds = seconds;
        _reportedUtc = nowUtc;
        _shownSeconds = int.MaxValue;
    }

    private void SetClock(int seconds, DateTime nowUtc)
    {
        // A report a second or two above what's showing is only the two clocks being out of step; a
        // bigger jump means the time really changed.
        if (seconds > SecondsLeft(nowUtc) + 2)
        {
            _shownSeconds = int.MaxValue;
        }

        _reportedSeconds = seconds;
        _reportedUtc = nowUtc;
    }

    private int SecondsLeft(DateTime nowUtc)
    {
        int left = Math.Max(0, _reportedSeconds - (int)Math.Max(0, (nowUtc - _reportedUtc).TotalSeconds));

        // Never backwards: a clock that goes 12, 11, 12 looks broken.
        return Math.Min(left, _shownSeconds);
    }

    private bool GivenUp(DateTime nowUtc) => nowUtc - _lastUpdateUtc >= GiveUpAfter;

    // A game that couldn't be saved has no code, and the one before it mustn't be shown in its place:
    // everyone looking at the screen would open the wrong game.
    private ArenaCode? CodeFor(ArenaSharedGame? latest) =>
        latest is not null && (_lastPlayedUtc is null || latest.EndedUtc >= _lastPlayedUtc)
            ? new ArenaCode(latest.CodeImage, latest.StartedAt)
            : null;

    private ArenaPhase PhaseAt(DateTime nowUtc, bool hasCode)
    {
        if (_status is null)
        {
            return ArenaPhase.Idle;
        }

        if (_endedUtc is DateTime ended)
        {
            TimeSpan since = nowUtc - ended - SettleTime;

            return since < TimeSpan.Zero ? ArenaPhase.Game
                : since < WinnerTime ? ArenaPhase.Winner
                : since < WinnerTime + PodiumTime ? ArenaPhase.Podium
                : since < WinnerTime + PodiumTime + ScoresTime ? ArenaPhase.Scores
                : hasCode && !_status.IsReplay && since < WinnerTime + PodiumTime + ScoresTime + CodeTime ? ArenaPhase.Code
                : ArenaPhase.Idle;
        }

        if (_status.Status == GameStatus.InGame)
        {
            return GivenUp(nowUtc) ? ArenaPhase.Idle : ArenaPhase.Game;
        }

        return _status.Status == GameStatus.GetReady && !_disconnected && !GivenUp(nowUtc) ? ArenaPhase.Ready : ArenaPhase.Idle;
    }

    public ArenaScreenView View(DateTime nowUtc, ArenaIdleData idle)
    {
        ArenaCode? code = CodeFor(idle.LatestGame);
        ArenaPhase phase = PhaseAt(nowUtc, code is not null);
        string brand = BrandConstants.ResolveAccentColor(idle.BrandHex);
        ArenaScreenView view = new()
        {
            Game = _game,
            Phase = phase,
            Brand = brand,
            OnBrand = BrandConstants.ReadableTextOn(brand)
        };

        if (phase == ArenaPhase.Idle)
        {
            _idleSinceUtc ??= nowUtc;
            return view with { Idle = IdleView(nowUtc - _idleSinceUtc.Value, nowUtc, idle), Code = code };
        }

        LaserGameStatusDTO status = _status!;
        view = view with { Replay = status.IsReplay };

        if (phase == ArenaPhase.Ready)
        {
            return view;
        }

        bool playing = phase == ArenaPhase.Game && _endedUtc is null;

        if (playing)
        {
            _shownSeconds = SecondsLeft(nowUtc);
        }

        // A live game is only solo if its mode says so, as one team can simply have scored first. Once
        // it's over, the winner is named by the same rule as the past games list.
        GameMode? mode = status.ModeOfScores();
        bool solo = _endedUtc is null
            ? mode?.IsSolo() ?? false
            : GameResultService.IsSoloGame(mode, status.PlayerScores.Select(x => x.Team));
        List<ArenaPlayer> players = Rank(status.PlayerScores);
        int red = status.PlayerScores.Where(x => x.Team == Team.Red).Sum(x => x.Score);
        int green = status.PlayerScores.Where(x => x.Team == Team.Green).Sum(x => x.Score);
        (string? winner, string result) = Winner(solo, players, red, green);
        int time = _shownSeconds == int.MaxValue ? 0 : _shownSeconds;

        return view with
        {
            // Holds at whatever it reached while the last scores settle, then the result covers it.
            Time = time,
            Timed = _timed,
            Total = _total > 0 ? Math.Max(_total, time) : 0,
            Mode = ModeName(mode),
            Solo = solo,
            Stale = playing && (_disconnected || nowUtc - _lastUpdateUtc >= StaleAfter),
            LastUpdate = RotaFormat.LocalTime(_lastUpdateUtc),
            Players = players,
            Red = red,
            Green = green,
            Winner = winner,
            Result = result,
            Code = phase == ArenaPhase.Code ? code : null
        };
    }

    /// <summary>Best first, equal scores sharing a place (1, 1, 3) and listed by gun number.</summary>
    public static List<ArenaPlayer> Rank(IEnumerable<PlayerScoreDTO> scores)
    {
        List<PlayerScoreDTO> ordered = [.. scores.OrderByDescending(x => x.Score).ThenBy(x => x.GunId)];

        return [.. ordered.Select(x => new ArenaPlayer(
            x.GunId,
            GunLabel.For(x.GunId, x.GunName),
            GunLabel.NameOrNull(x.GunName) is not null,
            x.Team switch { Team.Red => "red", Team.Green => "green", _ => null },
            x.Score,
            1 + ordered.Count(y => y.Score > x.Score)))];
    }

    /// <summary>Who won, and how the screen says so. The winner is null for a draw.</summary>
    public static (string? Winner, string Result) Winner(bool solo, List<ArenaPlayer> players, int red, int green)
    {
        if (solo)
        {
            return players.Count(x => x.Rank == 1) == 1 ? ("solo", $"{players[0].Label} wins") : (null, "Draw");
        }

        return red == green ? (null, "Draw") : red > green ? ("red", "Red wins") : ("green", "Green wins");
    }

    private static ArenaIdleView IdleView(TimeSpan idleFor, DateTime nowUtc, ArenaIdleData data)
    {
        List<ArenaNextItem> next = [.. data.Upcoming.Where(x => x.StartUtc > nowUtc).OrderBy(x => x.StartUtc).Take(3).Select(x => x.Item)];
        List<(ArenaIdlePage Page, TimeSpan For)> pages = [];

        if (!data.PlayedToday && data.Venue.Length > 0)
        {
            pages.Add((ArenaIdlePage.Quiet, HallPageTime));
        }

        if (data.TopScores.Count > 0)
        {
            pages.Add((ArenaIdlePage.Scores, HallPageTime));
        }

        // All zeros is a kiosk that doesn't report accuracy, not a record worth showing.
        if (data.BestAccuracy.Any(x => x.Value > 0))
        {
            pages.Add((ArenaIdlePage.Accuracy, HallPageTime));
        }

        // The quiet page already says what's next.
        if (data.PlayedToday && next.Count > 0)
        {
            pages.Add((ArenaIdlePage.Next, OtherPageTime));
        }

        if (pages.Count == 0)
        {
            pages.Add((ArenaIdlePage.Empty, HallPageTime));
        }

        double at = idleFor.TotalSeconds % pages.Sum(x => x.For.TotalSeconds);
        ArenaIdlePage page = pages[^1].Page;

        foreach ((ArenaIdlePage candidate, TimeSpan length) in pages)
        {
            if (at < length.TotalSeconds)
            {
                page = candidate;
                break;
            }

            at -= length.TotalSeconds;
        }

        return new ArenaIdleView(page, data.Venue, data.Period, data.OpeningHours, data.TopScores, data.BestAccuracy, next);
    }

    /// <summary>The mode as shown under the clock, or null for one that's unknown.</summary>
    public static string? ModeName(GameMode? mode) => mode switch
    {
        GameMode.StandardSolo => "Standard solo",
        GameMode.StandardTeam => "Standard team",
        GameMode.FastSolo => "Fast solo",
        GameMode.FastTeam => "Fast team",
        GameMode.SoloElimination => "Solo elimination",
        GameMode.TeamElimination => "Team elimination",
        GameMode.FastTeamElimination => "Fast team elimination",
        GameMode.TeamReload => "Team reload",
        GameMode.BirthdaySolo => "Birthday solo",
        GameMode.BirthdayTeam => "Birthday team",
        GameMode.Vampire => "Vampire",
        GameMode.Targets1 => "Targets 1",
        GameMode.Targets2 => "Targets 2",
        GameMode.Targets3 => "Targets 3",
        GameMode.Targets4 => "Targets 4",
        GameMode.ContinuousSolo => "Continuous solo",
        GameMode.ContinuousTeam => "Continuous team",
        GameMode.Zombie => "Zombies",
        _ => null
    };
}
