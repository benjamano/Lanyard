using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;

namespace Lanyard.Shared.LaserGame.Pipeline;

public interface IGameStateService
{
    event Action? GameStateChanged;
    event Action? GameStarted;
    event Action? GameEnded;

    event Action<PlayerHitDTO>? PlayerHit;

    event Action<TimeSpan>? TimeRemainingUpdated;

    /// <summary>Where the packets driving this state come from: the arena, or a recording being replayed.</summary>
    LaserPacketSource Source { get; }

    void HandleGameStarted();
    void HandleGameEnded();
    void HandleGameGetReady();
    void HandlePlayerHit(int shotGunId, int shotByGunId);

    void UpdateTimeRemaining(TimeSpan timeRemaining);

    /// <summary>
    /// Drops the current game, scores and countdown without raising GameEnded, and sets where
    /// the next packets come from, so neither live play nor a replay inherits the other's
    /// half-finished game. Call it through <see cref="ILaserPacketPipeline.SwitchSource"/>,
    /// which serialises it with packets and refuses to drop a live game in progress.
    /// </summary>
    void Reset(LaserPacketSource source);

    GameStatus GetGameStatus();
    TimeSpan GetTimeRemaining();

    LaserGameStatusDTO GetCurrentStatus();

    PlayerScoreDTO? GetPlayersScore(int gunId);
    List<PlayerScoreDTO> GetAllPlayerScores();
    void UpdatePlayerScore(PlayerScoreDTO playerScore);

    void UpdateGameMode(GameMode gameMode);
    GameMode? GetGameMode();

    /// <summary>
    /// Takes the mode and length staff set on the control box, null for one it didn't say. During a game
    /// they're for the next one, so they wait until this one has ended. Live ones that come during a replay
    /// are kept for when it's over, as the box won't send them again.
    /// </summary>
    void UpdateSettings(LaserPacketSource source, GameMode? gameMode, TimeSpan? gameLength);

    TimeSpan GetGameLength();
}
