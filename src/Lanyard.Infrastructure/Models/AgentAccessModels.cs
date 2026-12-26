using System.ComponentModel.DataAnnotations;

namespace Lanyard.Infrastructure.Models;

/// <summary>
/// Lets an AI agent (or script) use Lanyard as one person at one location, through the MCP server.
/// The agent gets that person's current roles on every request, never a copy from when the key was
/// made. Only a hash of the secret is stored. Revoked keys are kept, not deleted.
/// An app connected by signing in with Lanyard is the same thing with <see cref="ClientId"/> set and no
/// secret of its own: it holds short-lived <see cref="AgentOAuthToken"/>s instead.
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

    // Only for a connected app. Which app it is, the host it was sent back to when it connected, and
    // the one address its tokens are for.
    [MaxLength(AgentOAuthClient.MaxClientIdLength)]
    public string? ClientId { get; set; }

    [MaxLength(255)]
    public string? AppHost { get; set; }

    [MaxLength(300)]
    public string? Resource { get; set; }

    public const int MaxNameLength = 100;
}

public enum AgentOAuthTokenKind
{
    Code = 1,
    Access = 2,
    Refresh = 3
}

/// <summary>
/// A sign-in code, access token or refresh token belonging to a connected app. Only a hash is stored.
/// Has no company of its own: it is only ever found by its hash, and its key says whose it is.
/// </summary>
public class AgentOAuthToken
{
    public Guid Id { get; set; }

    public required Guid KeyId { get; set; }
    public AgentAccessKey? Key { get; set; }

    public required AgentOAuthTokenKind Kind { get; set; }

    [MaxLength(64)]
    public required string TokenHash { get; set; }

    public required DateTime CreatedUtc { get; set; }
    public required DateTime ExpiresUtc { get; set; }

    // Codes and refresh tokens work once. Checked on save, so two requests can't both use one, and
    // kept afterwards so a second use is recognised as a stolen copy.
    [ConcurrencyCheck]
    public DateTime? UsedUtc { get; set; }

    // Only for a code: what the app has to repeat or prove to exchange it.
    [MaxLength(43)]
    public string? CodeChallenge { get; set; }

    [MaxLength(AgentOAuthClient.MaxRedirectUriLength)]
    public string? RedirectUri { get; set; }
}

/// <summary>
/// An app that registered itself (RFC 7591). Anyone can do that, so a row here is a name and some
/// addresses the app claims, never a reason to trust it. Apps identified by a web address of their
/// own have no row.
/// </summary>
public class AgentOAuthClient
{
    public Guid Id { get; set; }

    [MaxLength(AgentAccessKey.MaxNameLength)]
    public required string Name { get; set; }

    public required List<string> RedirectUris { get; set; }

    public required DateTime CreatedUtc { get; set; }

    // When someone first agreed to connect it. Registrations nobody used are cleared out.
    public DateTime? UsedUtc { get; set; }

    public const int MaxClientIdLength = 500;
    public const int MaxRedirectUriLength = 1000;
}
