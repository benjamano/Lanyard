using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.LaserGame;
using Microsoft.Extensions.Logging;

namespace Lanyard.Shared.LaserGame.Pipeline;

public class LaserGameActions(ILogger<LaserGameActions> logger, IGameStateService _gameStateService) : ILaserGameActions
{
    private readonly ILogger<LaserGameActions> _logger = logger;

    private readonly IGameStateService _gameStateService = _gameStateService;

    // Warnings are kept on the kiosk's disk, and text where a number should be could be a player's name.
    private static string Hide(string field) =>
        string.Concat(field.Select(x => char.IsLetter(x) || x >= 0x80 ? 'x' : x));

    public void HandleTimingPacket(string[] packetData)
    {
        // Field 2 is the game mode, e.g. "@004". Read it before the start/end handling below so
        // the first status published for a new game already carries the right mode. One repeated once the
        // game is over still has that game's mode, which mustn't replace the next one's.
        bool alreadyOver = int.TryParse(packetData[3], out int left) && left <= 0 && _gameStateService.GetGameStatus() == GameStatus.NotStarted;

        if (!alreadyOver && LaserGameModes.TryParse(packetData[2], out GameMode gameMode))
        {
            _gameStateService.UpdateGameMode(gameMode);
        }

        if (int.TryParse(packetData[3], out int timeLeftSeconds))
        {
            if (timeLeftSeconds <= 0)
            {
                if (_gameStateService.GetGameStatus() == GameStatus.NotStarted)
                {
                    // GAME HAS ALREADY ENDED, NO NEED TO FIRE EVENT AGAIN
                    return;
                }

                _logger.LogInformation("Game end has been detected at {datetime}", DateTime.Now.ToString("g"));

                _gameStateService.HandleGameEnded();
            }
            else
            {
                // CHECK WITH STATE SERVICE TO SEE IF A GAME IS IN PROGRESS
                if (_gameStateService.GetGameStatus() == GameStatus.NotStarted)
                {
                    _logger.LogInformation("Game start has been detected at {datetime}", DateTime.Now.ToString("g"));

                    _gameStateService.HandleGameStarted();
                }

                _gameStateService.UpdateTimeRemaining(TimeSpan.FromSeconds(timeLeftSeconds));

                if (_logger.IsEnabled(LogLevel.Trace))
                {
                    _logger.LogTrace("Time left updated to {timeleft} seconds", timeLeftSeconds);
                }
            }
        }
        else
        {
            _logger.LogWarning("Invalid data parsed for the time left figure! Value: {timeleftValue}", Hide(packetData[3]));
        }
    }

    public void HandlePlayerScorePacket(string[] packetData)
    {
        if (int.TryParse(packetData[1], out int GunId) == false)
        {
            _logger.LogWarning("Invalid data parsed for the Gun ID figure! Value: {gunIdValue}", Hide(packetData[1]));

            return;
        }

        if (int.TryParse(packetData[3], out int Score) == false)
        {
            _logger.LogWarning("Invalid data parsed for the Score figure! Value: {scoreValue}", Hide(packetData[3]));
            return;
        }

        if (int.TryParse(packetData[7], out int Accuracy) == false)
        {
            _logger.LogWarning("Invalid data parsed for the Accuracy figure! Value: {accuracyValue}", Hide(packetData[7]));
            return;
        }

        if (int.TryParse(packetData[2], out int TeamId) == false)
        {
            _logger.LogWarning("Invalid data parsed for the Team ID figure! Value: {teamIdValue}", Hide(packetData[2]));
            return;
        }

        Team team = Team.Green;

        switch (TeamId)
        {
            case 0:
                team = Team.Red;
                break;
            case 2:
                team = Team.Green;
                break;

        }

        _gameStateService.UpdatePlayerScore(new PlayerScoreDTO { GunId = GunId, Score = Score, Accuracy = Accuracy, Team = team });

        if (_logger.IsEnabled(LogLevel.Trace))
        {
            _logger.LogTrace("Player score updated: GunId={gunId}, Score={score}, Accuracy={accuracy}, Team={team}", GunId, Score, Accuracy, team);
        }
    }

    // The box sends "@004   @01610  @0172" (mode, minutes, sound set) when its settings are changed. The
    // "@" it starts with makes the first of these parts empty.
    // A settings-changed packet's parts each start with one of these known prefixes. Checking
    // the count alone previously misrouted any real status-change packet that happened to also
    // split into 4 parts, silently skipping HandleGameStarted() - detection then only happened
    // one cycle later via the timing packet's countdown-moving heuristic.
    internal static bool LooksLikeSettings(string[] parts)
    {
        string[] settings = [.. parts.Where(p => !string.IsNullOrWhiteSpace(p))];

        return settings.Length is 3 or 4 && settings.All(p => p.StartsWith("016") || p.StartsWith("017") || p.StartsWith("00"));
    }

    /// <summary>The mode and length in a settings packet, null for one it doesn't say. False for any other packet.</summary>
    internal static bool TryReadSettings(string[] packetData, out GameMode? mode, out TimeSpan? length)
    {
        (mode, length) = (null, null);

        if (packetData.Length < 2 || packetData[0] != "4" || packetData[1].Split("@") is not string[] parts || !LooksLikeSettings(parts))
        {
            return false;
        }

        foreach (string value in parts)
        {
            if (value.StartsWith("016"))
            {
                if (int.TryParse(value[3..].Trim(), out int minutes))
                {
                    length = TimeSpan.FromMinutes(minutes);
                }
            }
            else if (value.StartsWith("017"))
            {
                // Sound set: 0171 is sound 1, 0172 is sound 2. Nothing uses it yet.
            }
            else if (LaserGameModes.TryParse(value, out GameMode gameMode))
            {
                mode = gameMode;
            }
        }

        return true;
    }

    public void HandleGameStatusPacket(string[] packetData)
    {
        string[] parts = packetData[1].Split("@");

        // "4, ,0", which the box sends every few seconds during a game.
        if (packetData[1] == " ")
        {
            return;
        }

        bool looksLikeSettingsPacket = TryReadSettings(packetData, out GameMode? mode, out TimeSpan? length);

        if (parts.Length == 4 && !looksLikeSettingsPacket)
        {
            _logger.LogWarning("Game status packet had 4 '@'-delimited parts but didn't match known settings-packet prefixes; treating as a status packet. Raw: {RawValue}", Hide(packetData[1]));
        }

        if (looksLikeSettingsPacket)
        {
            // THIS MEANS THE GAME'S SETTINGS HAVE CHANGED, NOT THE STATUS
            _logger.LogDebug("Game settings packet received. Raw: {RawValue}", packetData[1]);

            _gameStateService.UpdateSettings(_gameStateService.Source, mode, length);

            _logger.LogInformation("The control box's settings changed: mode {GameMode}, length {GameLength}", mode, length);
        }
        else if (int.TryParse(packetData[1].Replace("@", ""), out int gameStatusValue))
        {
            // THE GAMES STATUS HAS CHANGED
            GameStatus status = (GameStatus)gameStatusValue;
            switch (status)
            {
                case GameStatus.NotStarted:
                    if (_gameStateService.GetGameStatus() != GameStatus.NotStarted)
                    {
                        _logger.LogInformation("Game status updated to Not Started");
                        _gameStateService.HandleGameEnded();
                    }

                    break;
                case GameStatus.GetReady:
                    if (_gameStateService.GetGameStatus() != GameStatus.GetReady)
                    {
                        _logger.LogInformation("Game status updated to Get Ready");
                        _gameStateService.HandleGameGetReady();
                    }

                    break;
                case GameStatus.InGame:
                    if (_gameStateService.GetGameStatus() != GameStatus.InGame)
                    {
                        _logger.LogInformation("Game status updated to In Progress");
                        _gameStateService.HandleGameStarted();
                    }

                    break;
                default:
                    _logger.LogWarning("Received unknown game status value: {statusValue}", gameStatusValue);
                    break;
            }
        }
        else
        {
            _logger.LogWarning("Invalid data parsed for the Game Status figure! Value: {rawValue}", Hide(packetData[1]));
        }

    }

    public void HandleShotConfirmedPacket(string[] packetData)
    {
        if (int.TryParse(packetData[1], out int shotGunId) == false)
        {
            _logger.LogWarning("Invalid data parsed for the Shot Gun ID figure! Value: {shooterGunIdValue}", Hide(packetData[1]));

            return;
        }

        if (int.TryParse(packetData[2], out int shotByGunId) == false)
        {
            _logger.LogWarning("Invalid data parsed for the Shot by Gun ID figure! Value: {shotGunId}", Hide(packetData[2]));
            return;
        }

        if (_logger.IsEnabled(LogLevel.Trace))
        {
            _logger.LogTrace("Shot confirmed: ShooterGunId={shotByGunId}, TargetGunId={shotGunId}", shotByGunId, shotGunId);
        }

        _gameStateService.HandlePlayerHit(shotGunId, shotByGunId);
    }
}
