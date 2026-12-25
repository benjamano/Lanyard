using System.ComponentModel.DataAnnotations;

namespace Lanyard.Infrastructure.Models;

/// <summary>
/// Lets an AI agent (or script) use Lanyard as one person at one location, through the MCP server.
/// The agent gets that person's current roles on every request, never a copy from when the key was
/// made. Only a hash of the secret is stored. Revoked keys are kept, not deleted.
/// </summary>
public class AgentAccessKey : ICompanyOwned
{
    public Guid Id { get; set; }

    [MaxLength(450)]
    public required string UserId { get; set; }
    public UserProfile? User { get; set; }

    public required int CompanyId { get; set; }
    public Company? Company { get; set; }

    public required int LocationId { get; set; }
    public Location? Location { get; set; }

    [MaxLength(MaxNameLength)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(64)]
    public string SecretHash { get; set; } = string.Empty;

    // The person's security stamp when the key was made. Changing a password (or anything else that
    // signs their other sessions out) changes the stamp, which ends the key too.
    [MaxLength(64)]
    public string SecurityStampHash { get; set; } = string.Empty;

    // The agent can look things up but not change anything.
    public bool IsReadOnly { get; set; }

    public DateTime CreatedUtc { get; set; }
    public DateTime ExpiresUtc { get; set; }

    // Throttled (see AgentAccessKeyService), so it is "roughly when", not an audit trail.
    public DateTime? LastUsedUtc { get; set; }

    public DateTime? RevokedUtc { get; set; }

    public bool IsActive { get; set; } = true;

    public const int MaxNameLength = 100;
}
