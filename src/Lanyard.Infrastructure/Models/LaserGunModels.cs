using System.ComponentModel.DataAnnotations;

namespace Lanyard.Infrastructure.Models;

/// <summary>
/// What a location calls one of its laser tag guns. The control box only sends gun numbers, so the
/// name is matched to the number when a score is shown. One row per number at a location, reused
/// when the gun is named again.
/// </summary>
public class LaserGun : ICompanyOwned
{
    public Guid Id { get; set; }
    public int CompanyId { get; set; }

    public int LocationId { get; set; }
    public Location? Location { get; set; }

    /// <summary>The number the control box uses for the gun.</summary>
    public int GunNumber { get; set; }

    [MaxLength(GunNameRules.MaxLength)]
    public string Name { get; set; } = string.Empty;

    /// <summary>False once the name is cleared: the gun goes by its number again.</summary>
    public bool IsActive { get; set; } = true;

    public DateTime CreateDate { get; set; }
    public DateTime UpdateDate { get; set; }
}
