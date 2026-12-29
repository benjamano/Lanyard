using System.ComponentModel.DataAnnotations;
using Lanyard.Infrastructure.Enum;
using Lanyard.Shared.Contracts;

namespace Lanyard.Infrastructure.Models;

/// <summary>
/// Something that happened to a kiosk, for its timeline. Says what the equipment did, never who:
/// nothing here may name or point at a person. Purged after KioskTimelineOptions.RetentionDays.
/// </summary>
public class KioskEvent : ICompanyOwned
{
    public Guid Id { get; set; }
    public int CompanyId { get; set; }

    public Guid ClientId { get; set; }
    public Client? Client { get; set; }

    public DateTime AtUtc { get; set; }

    public KioskEventKind Kind { get; set; }
    public KioskEventCause? Cause { get; set; }

    public int? DisplayIndex { get; set; }

    // Not a foreign key, so the history outlives a deleted show.
    public Guid? ShowId { get; set; }

    public int? GunCount { get; set; }

    [StringLength(ClientVersionFormat.MaxLength)]
    public string? FromVersion { get; set; }

    [StringLength(ClientVersionFormat.MaxLength)]
    public string? ToVersion { get; set; }
}
