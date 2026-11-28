using System;
using System.Collections.Generic;
using System.Text;
using Lanyard.Shared.Enum;

namespace Lanyard.Shared.DTO;

public class PlayerScoreDTO
{
    public int GunId { get; set; }
    public string? GunName { get; set; }

    public Team? Team { get; set; }

    public int Score { get; set; }
    public int Accuracy { get; set; }
}

public class PlayerHitDTO
{
    public int ShotByGunId { get; set; }
    public int ShotGunId { get; set; }

}

public class LaserGameStatusDTO
{
    public Guid ClientId { get; set; }

    public GameStatus Status { get; set; } = GameStatus.NotStarted;
    public int TimeRemainingSeconds { get; set; }
    public int TotalTimeSeconds { get; set; }
    public int PlayerCount { get; set; }

    /// <summary>
    /// The mode the control box last reported, or null until it has reported one (and always null
    /// from kiosks older than 1.0.50, which don't send it). Null means "assume teams".
    /// </summary>
    public GameMode? GameMode { get; set; }

    public List<PlayerScoreDTO> PlayerScores { get; set; } = [];

    public DateTime LastUpdateUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// True when a recording is being replayed rather than a real game played. The server must
    /// never record a replayed game. Older servers ignore the field; older kiosks never set it.
    /// </summary>
    public bool IsReplay { get; set; }
}
