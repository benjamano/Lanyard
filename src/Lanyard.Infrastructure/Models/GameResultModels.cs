using Lanyard.Shared.Enum;

namespace Lanyard.Infrastructure.Models;

// Append-only history of finished laser games. Written at the InGame -> NotStarted edge, corrected
// only by scores that arrive in the seconds after it (UpdateLateScoresAsync), and never soft-deleted - so unlike most models here there is no IsActive
// or DeleteDate. Live in-progress scores stay in the in-memory LaserGameStatusStore; only
// completed games land in the database.
public class GameResult : ICompanyOwned
{
    public Guid Id { get; set; }
    public int CompanyId { get; set; }

    public Guid ClientId { get; set; }
    public Client? Client { get; set; }

    // When the game finished (the InGame -> NotStarted edge).
    public DateTime PlayedAtUtc { get; set; }

    // When the game went InGame, as seen by the server. Null for games recorded before this was
    // captured, or when the server restarted mid-game and missed the start; readers then estimate
    // it as PlayedAtUtc - DurationSeconds.
    public DateTime? StartedAtUtc { get; set; }

    // Snapshot of the game's configured length, taken from LaserGameStatusDTO.TotalTimeSeconds.
    public int DurationSeconds { get; set; }

    // The mode the control box reported for the game. Null for games recorded before this was
    // saved, or from kiosks too old to send it (client 1.0.50+). Solo modes have no team winner.
    public GameMode? GameMode { get; set; }

    // The random code in the link that opens this game on a player's phone. Null when phone results
    // were switched off at the kiosk's location as the game ended, and such a game can't be opened.
    public string? ShareToken { get; set; }

    // Where a game with a ShareToken was played. Kept with the game because the kiosk can move, and
    // it's this location's phone results switch that decides whether the link still works.
    public int? ShareLocationId { get; set; }

    public virtual List<GameResultPlayerScore> PlayerScores { get; set; } = [];
}

public class GameResultPlayerScore
{
    public Guid Id { get; set; }

    public Guid GameResultId { get; set; }
    public GameResult? GameResult { get; set; }

    // The hardware identifies players by gun, not by person - there is no per-person identity
    // available from the packet stream, so leaderboards are per-gun.
    public int GunId { get; set; }

    // Always null in the table: nothing captures a player's name. Readers fill it in with the gun's
    // current name (GunNameLookup), so renaming a gun changes its old scores too.
    public string? PlayerName { get; set; }

    public int Score { get; set; }
    public int Accuracy { get; set; }

    // Nullable because Team has no "unassigned" member (Red = 0, Green = 2, no value 1), matching
    // PlayerScoreDTO.Team.
    public Team? Team { get; set; }
}
