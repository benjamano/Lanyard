using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Application.Services.Agents;

public static class AgentAccess
{
    // Authentication scheme and policy for the MCP endpoint. Never the default scheme, so a key
    // can't be used on Lanyard's pages or its other API routes.
    public const string Scheme = "Agent";
    public const string Policy = "AgentAccess";

    public const string TokenPrefix = "lka1";

    // Who may have a key.
    public const string CanUseAiAgents = "CanUseAiAgents";
    public const string Roles = "Admin," + CanUseAiAgents;

    public const string KeyIdClaim = "lanyard:agent_key_id";
    public const string ReadOnlyClaim = "lanyard:agent_read_only";
}

public record AgentAccessKeySummary(Guid Id, string Name, string LocationName, bool IsReadOnly, DateTime CreatedUtc, DateTime ExpiresUtc, DateTime? LastUsedUtc);

// Token is only ever available here, at the moment the key is made.
public record IssuedAgentAccessKey(Guid Id, string Token, DateTime ExpiresUtc);

public record AgentIdentity(Guid KeyId, UserProfile User, int LocationId, int CompanyId, bool IsReadOnly);

public interface IAgentAccessKeyService
{
    // The signed-in person's own working keys at the company they're signed in to, newest first.
    Task<Result<List<AgentAccessKeySummary>>> GetMyKeysAsync();

    // A key for the signed-in person at the location they're signed in to.
    Task<Result<IssuedAgentAccessKey>> CreateMyKeyAsync(string name, bool isReadOnly, int validForDays);

    Task<Result<bool>> RevokeMyKeyAsync(Guid keyId);

    // Checks the key and everything about its owner that could have changed since it was made.
    // Must run before the request has a signed-in user (see LocationSignInAccess).
    Task<Result<AgentIdentity>> ValidateAsync(string? token, CancellationToken cancellationToken = default);
}
