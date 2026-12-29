using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;

namespace Lanyard.Shared.LaserGame.Pipeline;

// Packets change this state on the capture thread while the status publisher snapshots it from its
// own loop, so every read and write takes _lock. Events are raised after the lock is released:
// the publisher snapshots inside GameStateChanged, and that takes the lock again.
public class GameStateService : IGameStateService
{
    public event Action? GameStateChanged;
    public event Action? GameStarted;
    public event Action? GameEnded;

    public event Action<PlayerHitDTO>? PlayerHit;

    public event Action<TimeSpan>? TimeRemainingUpdated;

    private readonly object _lock = new();

    private GameStatus _gameStatus = GameStatus.NotStarted;

    // Neither is cleared between games: the box only sends its settings when they change, so a game
    // with none sent before it has the last one's.
    private TimeSpan _gameLength = TimeSpan.Zero;
    private GameMode? _gameMode;

    // The scores stay up until the next game starts, so they need the mode they were played in.
    private GameMode? _scoresGameMode;

    // Set on the box during a game, for the one after it.
    private GameMode? _nextGameMode;
    private TimeSpan? _nextGameLength;

    // The real box's settings, kept while a replay has its own.
    private GameMode? _liveGameMode;
    private TimeSpan _liveGameLength = TimeSpan.Zero;

    private TimeSpan _timeRemaining = TimeSpan.Zero;

    private List<PlayerScoreDTO> _currentPlayerScores = [];

    private LaserPacketSource _source = LaserPacketSource.Live;

    public LaserPacketSource Source
    {
        get
        {
            lock (_lock)
            {
                return _source;
            }
        }
    }

    public void Reset(LaserPacketSource source)
    {
        lock (_lock)
        {
            if (_source == LaserPacketSource.Live)
            {
                (_liveGameMode, _liveGameLength) = (_gameMode, _gameLength);
            }

            _source = source;
            _gameStatus = GameStatus.NotStarted;
            _timeRemaining = TimeSpan.Zero;
            _currentPlayerScores = [];

            // The other source's mode would put its layout on this one's scoreboard.
            (_gameMode, _gameLength) = source == LaserPacketSource.Live ? (_liveGameMode, _liveGameLength) : (null, TimeSpan.Zero);
            _scoresGameMode = null;
            _nextGameMode = null;
            _nextGameLength = null;
        }

        // Deliberately no GameEnded: nothing finished, the game was abandoned. The publish this
        // raises carries IsReplay for the new source, and LaserPacketPipeline.SwitchSource never
        // resets a live game in progress, so the server can't read a reset as a game ending.
        GameStateChanged?.Invoke();
    }

    public void HandleGameStarted()
    {
        GameStarted?.Invoke();

        lock (_lock)
        {
            _gameStatus = GameStatus.InGame;
            _currentPlayerScores = [];
            _scoresGameMode = _gameMode;
        }

        GameStateChanged?.Invoke();
    }

    public void HandleGameEnded()
    {
        GameEnded?.Invoke();

        lock (_lock)
        {
            _gameStatus = GameStatus.NotStarted;
        }

        // Fire the transition publish before clearing TimeRemaining or taking the next game's settings: the server's
        // edge-triggered game-result recording (SignalRControlHub.UpdateLaserGameStatus ->
        // GameResultService.RecordCompletedGameAsync) reads TotalTimeSeconds off this exact
        // publish to persist the finished game's duration, so the real values must still be in
        // place when GameStateChanged fires here. The publisher snapshots status changes inside
        // this call, so the snapshot it sends keeps them.
        GameStateChanged?.Invoke();

        // Only now clear the countdown, so a later republish during the idle window (e.g. a
        // stray score packet) can't keep echoing this finished game's stale countdown.
        // Deliberately NOT touching CurrentPlayerScores - that persists until HandleGameStarted()
        // by design (see the comment in SignalRControlHub.UpdateLaserGameStatus).
        bool changed;

        lock (_lock)
        {
            _timeRemaining = TimeSpan.Zero;
            changed = TakeNextSettings();
        }

        if (changed)
        {
            GameStateChanged?.Invoke();
        }
    }

    // Call with _lock held.
    private bool TakeNextSettings()
    {
        (GameMode? mode, TimeSpan length) = (_nextGameMode ?? _gameMode, _nextGameLength ?? _gameLength);
        bool changed = mode != _gameMode || length != _gameLength;
        (_gameMode, _gameLength) = (mode, length);
        (_nextGameMode, _nextGameLength) = (null, null);

        return changed;
    }

    public void HandleGameGetReady()
    {
        lock (_lock)
        {
            _gameStatus = GameStatus.GetReady;

            // The end of the last game may have been missed.
            TakeNextSettings();
        }

        GameStateChanged?.Invoke();
    }

    public void HandlePlayerHit(int shotGunId, int shotByGunId)
    {
        PlayerHit?.Invoke(new PlayerHitDTO { ShotByGunId = shotByGunId, ShotGunId = shotGunId });
        GameStateChanged?.Invoke();
    }

    public void UpdateTimeRemaining(TimeSpan timeRemaining)
    {
        lock (_lock)
        {
            _timeRemaining = timeRemaining;
        }

        TimeRemainingUpdated?.Invoke(timeRemaining);
        GameStateChanged?.Invoke();
    }

    public TimeSpan GetTimeRemaining()
    {
        lock (_lock)
        {
            return _timeRemaining;
        }
    }

    public TimeSpan GetTotalGameTime()
    {
        return GetGameLength();
    }

    public GameStatus GetGameStatus()
    {
        lock (_lock)
        {
            return _gameStatus;
        }
    }

    public LaserGameStatusDTO GetCurrentStatus()
    {
        lock (_lock)
        {
            // Copies, not the live entries: a snapshot can sit in the publisher's queue while
            // later score packets update the same guns.
            List<PlayerScoreDTO> playerScores = _currentPlayerScores.Select(Copy).ToList();

            return new LaserGameStatusDTO
            {
                Status = _gameStatus,
                TimeRemainingSeconds = (int)Math.Max(0, _timeRemaining.TotalSeconds),
                TotalTimeSeconds = (int)Math.Max(0, _gameLength.TotalSeconds),
                PlayerCount = playerScores.Count,
                GameMode = _gameMode,
                ScoresGameMode = _scoresGameMode,
                PlayerScores = playerScores,
                LastUpdateUtc = DateTime.UtcNow,
                IsReplay = _source == LaserPacketSource.Replay
            };
        }
    }

    public PlayerScoreDTO? GetPlayersScore(int gunId)
    {
        lock (_lock)
        {
            PlayerScoreDTO? score = _currentPlayerScores.Find(x => x.GunId == gunId);

            return score == null ? null : Copy(score);
        }
    }

    public List<PlayerScoreDTO> GetAllPlayerScores()
    {
        lock (_lock)
        {
            return _currentPlayerScores.Select(Copy).ToList();
        }
    }

    public void UpdatePlayerScore(PlayerScoreDTO playerScore)
    {
        lock (_lock)
        {
            PlayerScoreDTO? existingScore = _currentPlayerScores.Find(x => x.GunId == playerScore.GunId);
            if (existingScore != null)
            {
                // Accuracy and Team have to be copied across too, not just Score. Every score packet
                // carries a fresh accuracy figure, so only assigning Score froze accuracy at whatever
                // the gun's first packet of the game reported - near-zero, a few shots in.
                existingScore.Score = playerScore.Score;
                existingScore.Accuracy = playerScore.Accuracy;
                existingScore.Team = playerScore.Team;
            }
            else
            {
                _currentPlayerScores.Add(playerScore);
            }
        }

        GameStateChanged?.Invoke();
    }

    public void UpdateGameMode(GameMode gameMode)
    {
        lock (_lock)
        {
            // Every timing packet repeats the mode, so only publish when it actually changes.
            if (_gameMode == gameMode)
            {
                return;
            }

            _gameMode = gameMode;

            if (_gameStatus == GameStatus.InGame)
            {
                _scoresGameMode = gameMode;
            }
        }

        GameStateChanged?.Invoke();
    }

    public GameMode? GetGameMode()
    {
        lock (_lock)
        {
            return _gameMode;
        }
    }

    public void UpdateSettings(LaserPacketSource source, GameMode? gameMode, TimeSpan? gameLength)
    {
        lock (_lock)
        {
            if (source != _source)
            {
                if (source == LaserPacketSource.Live)
                {
                    (_liveGameMode, _liveGameLength) = (gameMode ?? _liveGameMode, gameLength ?? _liveGameLength);
                }

                return;
            }

            _nextGameMode = gameMode ?? _nextGameMode;
            _nextGameLength = gameLength ?? _nextGameLength;

            if (_gameStatus == GameStatus.InGame || !TakeNextSettings())
            {
                return;
            }
        }

        GameStateChanged?.Invoke();
    }

    public TimeSpan GetGameLength()
    {
        lock (_lock)
        {
            return _gameLength;
        }
    }

    private static PlayerScoreDTO Copy(PlayerScoreDTO score) => new()
    {
        GunId = score.GunId,
        GunName = score.GunName,
        Team = score.Team,
        Score = score.Score,
        Accuracy = score.Accuracy,
    };
}
