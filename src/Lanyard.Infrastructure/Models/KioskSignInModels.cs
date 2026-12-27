using Lanyard.Infrastructure.Enum;

namespace Lanyard.Infrastructure.Models;

/// <summary>
/// One person signing in on one kiosk screen. A record only: whether a screen is signed in right
/// now is held in memory by KioskSessionService and never read back from here, so a restart always
/// signs everybody out. Purged after KioskSignInOptions.RetentionDays.
/// </summary>
public class KioskSignIn : ICompanyOwned
{
    public Guid Id { get; set; }
    public int CompanyId { get; set; }

    public Guid ClientId { get; set; }
    public Client? Client { get; set; }

    public int DisplayIndex { get; set; }

    // The name is read through the link, never copied. Deleted by a GDPR erasure (GdprService).
    public required string UserId { get; set; }
    public UserProfile? User { get; set; }

    public KioskSignInMethod Method { get; set; }

    public DateTime StartedAtUtc { get; set; }

    // Both null while it is open. At most one open row per screen (unique index).
    public DateTime? EndedAtUtc { get; set; }
    public KioskSignInEndReason? EndReason { get; set; }
}
