using Lanyard.Shared.Enum;

namespace Lanyard.Infrastructure.DTO;

public class HallOfFameEntryDTO
{
    public int GunId { get; set; }

    // The gun's name at its kiosk's location, or null when it has none. Show it with GunLabel.
    public string? PlayerName { get; set; }

    public int Score { get; set; }
    public int Accuracy { get; set; }
    public Team? Team { get; set; }

    public DateTime PlayedAtUtc { get; set; }
}

// One finished game for the Laser game status widget's history list.
public class RecentGameDTO
{
    public Guid Id { get; set; }

    public DateTime StartedAtUtc { get; set; }

    // True when the game has no recorded start, so StartedAtUtc is PlayedAtUtc - DurationSeconds.
    // Wrong by however early the game was stopped, so the UI marks it as approximate.
    public bool StartIsEstimate { get; set; }

    public DateTime EndedAtUtc { get; set; }

    public int PlayerCount { get; set; }

    // A solo game: every player for themselves, so the winner is the top gun, never a team.
    public bool IsSolo { get; set; }

    // Highest total first. Empty for a solo game, or a free-for-all where nobody had a team.
    public List<RecentGameTeamTotalDTO> TeamTotals { get; set; } = [];

    // Set when a team won outright.
    public Team? WinningTeam { get; set; }

    // Set for a solo game (or when nobody had a team), where the top-scoring gun is the winner.
    public int? WinningGunId { get; set; }

    // Null when that gun has no name. Show it with GunLabel.
    public string? WinningGunName { get; set; }

    public int WinningScore { get; set; }

    // Two or more teams (or guns, in a free-for-all) tied on the top score.
    public bool IsDraw { get; set; }
}

public class RecentGameTeamTotalDTO
{
    public Team Team { get; set; }
    public int TotalScore { get; set; }
}

public class HallOfFameTeamTotalDTO
{
    public Team Team { get; set; }
    public int TotalScore { get; set; }
    public int GameCount { get; set; }
}

// The top guns, loaded together because they share a look-up of gun names. Shared between circuits
// by HallOfFameCache, so treat it as read-only.
public class HallOfFameBoardsDTO
{
    public IReadOnlyList<HallOfFameEntryDTO> TopScores { get; init; } = [];
    public IReadOnlyList<HallOfFameEntryDTO> TopAccuracy { get; init; } = [];
}

// Everything one Hall of Fame widget shows. The team totals come straight from HallOfFameCache, so
// treat it as read-only.
public class HallOfFameSnapshotDTO
{
    public IReadOnlyList<HallOfFameEntryDTO> TopScores { get; init; } = [];
    public IReadOnlyList<HallOfFameEntryDTO> TopAccuracy { get; init; } = [];
    public IReadOnlyList<HallOfFameTeamTotalDTO> TeamTotals { get; init; } = [];
}
