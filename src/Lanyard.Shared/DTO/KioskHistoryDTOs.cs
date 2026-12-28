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
}

public class KioskHistoryReplyDTO
{
    public Guid RequestId { get; set; }

    /// <summary>Why there's no answer, worded for staff.</summary>
    public string? Error { get; set; }

    public KioskLogPageDTO? Log { get; set; }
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
