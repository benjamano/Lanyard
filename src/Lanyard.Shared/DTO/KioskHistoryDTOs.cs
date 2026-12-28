namespace Lanyard.Shared.DTO;

/// <summary>
/// Sent by the server with <c>ClientHubMethods.RequestKioskHistory</c>, asking for something the
/// kiosk keeps on its disk. One of the searches is set. The kiosk says at once whether it will look,
/// and sends a <see cref="KioskHistoryReplyDTO"/> with the same id when it has.
/// </summary>
public class KioskHistoryRequestDTO
{
    public Guid RequestId { get; set; }

    public KioskLogSearchDTO? Log { get; set; }
    public LaserGameSearchDTO? Games { get; set; }
    public LaserPacketSearchDTO? Packets { get; set; }
}

public class KioskHistoryReplyDTO
{
    public Guid RequestId { get; set; }

    /// <summary>Why there's no answer, worded for staff.</summary>
    public string? Error { get; set; }

    public KioskLogPageDTO? Log { get; set; }
    public LaserGameListDTO? Games { get; set; }
    public LaserPacketPageDTO? Packets { get; set; }
}

public class KioskLogSearchDTO
{
    public DateTime? FromUtc { get; set; }
    public DateTime? ToUtc { get; set; }

    /// <summary>A Microsoft.Extensions.Logging level name: that level and anything worse.</summary>
    public string? MinimumLevel { get; set; }

    /// <summary>Only lines with this in their message or category, ignoring case.</summary>
    public string? Contains { get; set; }

    /// <summary>Only lines before this place: a <see cref="KioskLogPageDTO.Before"/> from the last page.</summary>
    public string? Before { get; set; }

    public int MaxLines { get; set; }
}

public class KioskLogPageDTO
{
    /// <summary>Oldest first, already redacted.</summary>
    public List<ClientLogLineDTO> Lines { get; set; } = [];

    /// <summary>Where to carry on from for older lines, or null when there are no more.</summary>
    public string? Before { get; set; }

    /// <summary>The start of the first day the kiosk still has, or null when it has nothing.</summary>
    public DateTime? KeptSinceUtc { get; set; }

    /// <summary>Lines it couldn't save and hasn't been able to say so in the log, usually because its disk is full.</summary>
    public long LinesNotSaved { get; set; }

    public string? ClientVersion { get; set; }
}

/// <summary>Which of the laser games a kiosk recorded by itself. Newest first when there are too many to send.</summary>
public class LaserGameSearchDTO
{
    public DateTime? FromUtc { get; set; }
    public DateTime? ToUtc { get; set; }
    public int MaxGames { get; set; }
}

public class LaserGameListDTO
{
    /// <summary>Newest first.</summary>
    public List<RecordedLaserGameDTO> Games { get; set; } = [];

    /// <summary>True when there are older ones that match.</summary>
    public bool More { get; set; }

    /// <summary>When the oldest game the kiosk still has started, or null when it has none.</summary>
    public DateTime? KeptSinceUtc { get; set; }

    /// <summary>Why games aren't being kept at the moment, worded for staff, or null.</summary>
    public string? Problem { get; set; }
}

public class RecordedLaserGameDTO
{
    public string Id { get; set; } = string.Empty;
    public DateTime StartedUtc { get; set; }

    /// <summary>Null while it's being played, or when the kiosk never saw it end.</summary>
    public DateTime? EndedUtc { get; set; }

    // The rest are null when the file was cut off, or is still being written.
    public long? Packets { get; set; }
    public long? Unrecognised { get; set; }
    public long? Dropped { get; set; }
}

public class LaserPacketSearchDTO
{
    public string GameId { get; set; } = string.Empty;

    /// <summary>Only packets after this number: a <see cref="LaserPacketPageDTO.After"/> from the last page.</summary>
    public int After { get; set; }

    /// <summary>Seconds from the start of the game, which can be before it.</summary>
    public double? FromSeconds { get; set; }
    public double? ToSeconds { get; set; }

    public bool UnrecognisedOnly { get; set; }
    public int MaxPackets { get; set; }
}

public class LaserPacketPageDTO
{
    public DateTime StartedUtc { get; set; }

    /// <summary>In the order they came.</summary>
    public List<RecordedLaserPacketDTO> Packets { get; set; } = [];

    /// <summary>Where to carry on from, or null when there are no more.</summary>
    public int? After { get; set; }
}

public class RecordedLaserPacketDTO
{
    /// <summary>Its place in the recording, from 1.</summary>
    public int Number { get; set; }

    /// <summary>From the start of the game. Less than zero for one from just before it.</summary>
    public long OffsetMs { get; set; }

    public byte[] Payload { get; set; } = [];

    /// <summary>True when letters in it were replaced with "x" before it was kept.</summary>
    public bool Masked { get; set; }
}
