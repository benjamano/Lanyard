using Lanyard.Application.Services.Authentication;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Agents;

// Issues and checks AI agent keys, and checks connected apps' access tokens (AgentConnectionService
// issues those). A key is "lka1.<key id>.<secret>", the same shape as a kiosk credential: the id finds
// the row and only a SHA-256 of the 256-bit random secret is stored.
//
// Nothing about the owner is cached. An agent makes a handful of requests a minute, and losing a
// role, a location or the account has to stop it on its next one.
public class AgentAccessKeyService(
    IDbContextFactory<ApplicationDbContext> factory,
    ISystemDbContextFactory systemFactory,
    ICurrentUserAccessor currentUser,
    AgentKeyRules rules,
    TimeProvider timeProvider,
    ILogger<AgentAccessKeyService> logger) : IAgentAccessKeyService
{
    public const int MaxValidForDays = 365;

    // One answer for every bad key, so it says nothing about which keys or accounts exist. The real
    // reason is in the log.
    public const string InvalidKeyMessage = "The access key is not valid.";

    private static readonly TimeSpan LastUsedThrottle = TimeSpan.FromMinutes(5);

    public async Task<Result<List<AgentAccessKeySummary>>> GetMyKeysAsync()
    {
        try
        {
            Result<string> userId = await currentUser.GetCurrentUserIdAsync();

            if (!userId.IsSuccess)
            {
                return Result<List<AgentAccessKeySummary>>.Fail(userId.Error!);
            }

            DateTime now = timeProvider.GetUtcNow().UtcDateTime;

            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            List<AgentAccessKeySummary> keys = await ctx.AgentAccessKeys
                .AsNoTracking()
                .TagWith("The signed-in person's working AI agent keys, for their account page")
                .TagWithCallSite()
                .Where(x => x.UserId == userId.Data && x.IsActive && x.ExpiresUtc > now)
                .OrderByDescending(x => x.CreatedUtc)
                .Select(x => new AgentAccessKeySummary(x.Id, x.Name, x.Location!.Name, x.IsReadOnly, x.CreatedUtc, x.ExpiresUtc, x.LastUsedUtc, x.AppHost))
                .ToListAsync();

            return Result<List<AgentAccessKeySummary>>.Ok(keys);
        }
        catch (Exception ex)
        {
            return Result<List<AgentAccessKeySummary>>.Fail($"Failed to load your access keys: {ex.Message}");
        }
    }

    public async Task<Result<IssuedAgentAccessKey>> CreateMyKeyAsync(string name, bool isReadOnly, int validForDays)
    {
        try
        {
            string trimmed = name?.Trim() ?? string.Empty;

            if (trimmed.Length is 0 or > AgentAccessKey.MaxNameLength)
            {
                return Result<IssuedAgentAccessKey>.Fail($"Enter a name of up to {AgentAccessKey.MaxNameLength} characters.");
            }

            if (validForDays is < 1 or > MaxValidForDays)
            {
                return Result<IssuedAgentAccessKey>.Fail($"A key can last between 1 and {MaxValidForDays} days.");
            }

            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();
            Result<AgentAccessKey> prepared = await rules.PrepareMyKeyAsync(ctx, trimmed, isReadOnly);

            if (!prepared.IsSuccess)
            {
                return Result<IssuedAgentAccessKey>.Fail(prepared.Error!);
            }

            AgentAccessKey key = prepared.Data!;
            string secret = AgentKeyRules.NewSecret();
            key.SecretHash = AgentKeyRules.Hash(secret);
            key.ExpiresUtc = key.CreatedUtc.AddDays(validForDays);

            ctx.AgentAccessKeys.Add(key);
            await ctx.SaveChangesAsync();

            logger.LogInformation("{UserId} made AI agent key {KeyId} at location {LocationId} (read only: {IsReadOnly})", key.UserId, key.Id, key.LocationId, isReadOnly);

            return Result<IssuedAgentAccessKey>.Ok(new IssuedAgentAccessKey(key.Id, $"{AgentAccess.TokenPrefix}.{key.Id:N}.{secret}", key.ExpiresUtc));
        }
        catch (Exception ex)
        {
            return Result<IssuedAgentAccessKey>.Fail($"Failed to make the access key: {ex.Message}");
        }
    }

    public async Task<Result<bool>> RevokeMyKeyAsync(Guid keyId)
    {
        try
        {
            Result<string> userId = await currentUser.GetCurrentUserIdAsync();

            if (!userId.IsSuccess)
            {
                return Result<bool>.Fail(userId.Error!);
            }

            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            AgentAccessKey? key = await ctx.AgentAccessKeys
                .TagWith("One of the signed-in person's AI agent keys, to revoke it")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == keyId && x.UserId == userId.Data && x.IsActive);

            if (key is null)
            {
                return Result<bool>.Fail("Access key not found.");
            }

            key.IsActive = false;
            key.RevokedUtc = timeProvider.GetUtcNow().UtcDateTime;
            await ctx.SaveChangesAsync();

            logger.LogInformation("{UserId} revoked AI agent key {KeyId}", userId.Data, keyId);

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail($"Failed to revoke the access key: {ex.Message}");
        }
    }

    public async Task<Result<AgentIdentity>> ValidateAsync(string? token, string resource, CancellationToken cancellationToken = default)
    {
        // The system factory: nobody is signed in yet, and finding out whose key this is comes first.
        await using ApplicationDbContext ctx = await systemFactory.CreateDbContextAsync(cancellationToken);

        Result<AgentAccessKey> found = token?.StartsWith($"{AgentAccess.AppTokenPrefix}.", StringComparison.Ordinal) == true
            ? await FindByAppTokenAsync(ctx, token, resource, cancellationToken)
            : await FindByKeyAsync(ctx, token, cancellationToken);

        if (!found.IsSuccess)
        {
            return Refuse(null, found.Error!);
        }

        AgentAccessKey key = found.Data!;
        Result<UserProfile> owner = await rules.CheckStillAllowedAsync(key);

        if (!owner.IsSuccess)
        {
            return Refuse(key.Id, owner.Error!);
        }

        DateTime now = timeProvider.GetUtcNow().UtcDateTime;

        if (key.LastUsedUtc is not DateTime last || now - last > LastUsedThrottle)
        {
            key.LastUsedUtc = now;
            await ctx.SaveChangesAsync(cancellationToken);
        }

        return Result<AgentIdentity>.Ok(new AgentIdentity(key.Id, owner.Data!, key.LocationId, key.CompanyId, key.IsReadOnly));
    }

    private static async Task<Result<AgentAccessKey>> FindByKeyAsync(ApplicationDbContext ctx, string? token, CancellationToken cancellationToken)
    {
        if (!TryParse(token, out Guid keyId, out string secret))
        {
            return Result<AgentAccessKey>.Fail("malformed");
        }

        AgentAccessKey? key = await ctx.AgentAccessKeys
            .TagWith("AI agent key by id, to check a request to the MCP server")
            .TagWithCallSite()
            .FirstOrDefaultAsync(x => x.Id == keyId, cancellationToken);

        // A connected app has no secret, so its id must never work as a key.
        return key is not null && key.ClientId is null && AgentKeyRules.Matches(key.SecretHash, secret)
            ? Result<AgentAccessKey>.Ok(key)
            : Result<AgentAccessKey>.Fail($"unknown key {keyId} or wrong secret");
    }

    private async Task<Result<AgentAccessKey>> FindByAppTokenAsync(ApplicationDbContext ctx, string token, string resource, CancellationToken cancellationToken)
    {
        string hash = AgentKeyRules.Hash(token);
        DateTime now = timeProvider.GetUtcNow().UtcDateTime;

        AgentOAuthToken? row = await ctx.AgentOAuthTokens
            .TagWith("A connected AI app's access token by its hash, to check a request to the MCP server")
            .TagWithCallSite()
            .Include(x => x.Key)
            .FirstOrDefaultAsync(x => x.TokenHash == hash && x.Kind == AgentOAuthTokenKind.Access && x.ExpiresUtc > now, cancellationToken);

        return row?.Key is AgentAccessKey key && key.Resource == resource
            ? Result<AgentAccessKey>.Ok(key)
            : Result<AgentAccessKey>.Fail("unknown or expired app token, or one for another address");
    }

    private Result<AgentIdentity> Refuse(Guid? keyId, string reason)
    {
        logger.LogWarning("Refused AI agent key {KeyId}: {Reason}", keyId, reason);

        return Result<AgentIdentity>.Fail(InvalidKeyMessage);
    }

    private static bool TryParse(string? token, out Guid keyId, out string secret)
    {
        keyId = Guid.Empty;
        secret = string.Empty;

        string[] parts = token?.Trim().Split('.') ?? [];

        if (parts.Length != 3 || parts[0] != AgentAccess.TokenPrefix || parts[2].Length == 0 || !Guid.TryParseExact(parts[1], "N", out keyId))
        {
            return false;
        }

        secret = parts[2];
        return true;
    }
}
