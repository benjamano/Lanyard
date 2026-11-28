using System.ComponentModel.DataAnnotations;

namespace Lanyard.Infrastructure.Models;

/// <summary>
/// A laser game recording a kiosk uploaded: its control box packets, stored as a .lanyardcap file
/// in the company's "Packet captures" folder in File Manager. Replaying it never writes a
/// <see cref="GameResult"/>. Soft-deleted with <see cref="DeleteDate"/>; the file itself stays in
/// File Manager until someone deletes it there.
/// </summary>
public class PacketRecording : ICompanyOwned
{
    public Guid Id { get; set; }
    public int CompanyId { get; set; }

    /// <summary>The kiosk that recorded it.</summary>
    public Guid ClientId { get; set; }
    public Client? Client { get; set; }

    public Guid FileId { get; set; }
    public FileMetadata? File { get; set; }

    /// <summary>When recording started, from the file's header.</summary>
    public DateTime RecordedAtUtc { get; set; }

    public DateTime UploadedAtUtc { get; set; }

    public long DurationMs { get; set; }
    public long PacketCount { get; set; }

    /// <summary>Packets the kiosk couldn't keep up with while recording.</summary>
    public long DroppedCount { get; set; }

    /// <summary>Whole games (a start and an end) in the recording.</summary>
    public int GameCount { get; set; }

    /// <summary>False when the kiosk stopped mid-write (no footer), so the end may be missing.</summary>
    public bool IsComplete { get; set; }

    [MaxLength(200)]
    public string? Note { get; set; }

    [MaxLength(32)]
    public string? ClientVersion { get; set; }

    /// <summary>The Admin who pressed Record, when the server still remembered by upload time.</summary>
    [MaxLength(450)]
    public string? RecordedByUserId { get; set; }

    public DateTime? DeleteDate { get; set; }
}
