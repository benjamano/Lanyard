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

    // A connected app's access token, and its one-time codes and refresh tokens, which open nothing.
    public const string AppTokenPrefix = "lkt1";
    public const string AppSecretPrefix = "lkx1";

    // What a connected app can ask for. The person decides, and Lanyard says which it was.
    public const string ReadScope = "read";
    public const string WriteScope = "write";

    // Who may have a key.
    public const string CanUseAiAgents = "CanUseAiAgents";
    public const string Roles = "Admin," + CanUseAiAgents;

    public const string KeyIdClaim = "lanyard:agent_key_id";
    public const string ReadOnlyClaim = "lanyard:agent_read_only";
}

// AppHost is where a connected app was sent back to, and null for a key.
public record AgentAccessKeySummary(
    Guid Id, string Name, string LocationName, bool IsReadOnly, DateTime CreatedUtc, DateTime ExpiresUtc, DateTime? LastUsedUtc, string? AppHost = null);

// Token is only ever available here, at the moment the key is made.
public record IssuedAgentAccessKey(Guid Id, string Token, DateTime ExpiresUtc);

public record AgentIdentity(Guid KeyId, UserProfile User, int LocationId, int CompanyId, bool IsReadOnly);

public interface IAgentAccessKeyService
{
    // The signed-in person's own working keys and connected apps at the company they're signed in to, newest first.
    Task<Result<List<AgentAccessKeySummary>>> GetMyKeysAsync();

    // A key for the signed-in person at the location they're signed in to.
    Task<Result<IssuedAgentAccessKey>> CreateMyKeyAsync(string name, bool isReadOnly, int validForDays);

    Task<Result<bool>> RevokeMyKeyAsync(Guid keyId);

    // Checks a key or a connected app's access token, and everything about its owner that could have
    // changed since it was made. An app's token is only good at the address (resource) it was made for.
    // Must run before the request has a signed-in user (see LocationSignInAccess).
    Task<Result<AgentIdentity>> ValidateAsync(string? token, string resource, CancellationToken cancellationToken = default);
}
