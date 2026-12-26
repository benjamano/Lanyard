using System.Security.Cryptography;
using System.Text;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Demo;
using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Agents;

// Issues and checks AI agent keys. A key is "lka1.<key id>.<secret>", the same shape as a kiosk
// credential: the id finds the row and only a SHA-256 of the 256-bit random secret is stored.
//
// Nothing about the owner is cached. An agent makes a handful of requests a minute, and losing a
// role, a location or the account has to stop it on its next one.
public class AgentAccessKeyService(
    IDbContextFactory<ApplicationDbContext> factory,
    ISystemDbContextFactory systemFactory,
    UserManager<UserProfile> userManager,
    ICurrentUserAccessor currentUser,
    ICurrentLocationContext locationContext,
    ICompanyLocationService companyLocationService,
    IDemoGuard demoGuard,
    TimeProvider timeProvider,
    ILogger<AgentAccessKeyService> logger) : IAgentAccessKeyService
{
    public const int MaxValidForDays = 365;
    public const int MaxKeysPerPerson = 10;

    // One answer for every bad key, so it says nothing about which keys or accounts exist. The real
    // reason is in the log.
    public const string InvalidKeyMessage = "The access key is not valid.";

    private const int SecretBytes = 32;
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
                .Select(x => new AgentAccessKeySummary(x.Id, x.Name, x.Location!.Name, x.IsReadOnly, x.CreatedUtc, x.ExpiresUtc, x.LastUsedUtc))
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

            // Everyone shares the demo accounts, so a key made there would work for strangers.
            if (await demoGuard.IsDemoSessionAsync())
            {
                return Result<IssuedAgentAccessKey>.Fail(DemoGuard.NotInDemoMessage);
            }

            Result<string> userId = await currentUser.GetCurrentUserIdAsync();
            UserProfile? user = userId.IsSuccess ? await userManager.FindByIdAsync(userId.Data!) : null;

            if (user is null)
            {
                return Result<IssuedAgentAccessKey>.Fail("Please sign in again.");
            }

            if (!await MayUseAgentsAsync(user))
            {
                return Result<IssuedAgentAccessKey>.Fail("Your account isn't allowed to use AI agents.");
            }

            Result<LocationScope> scope = await locationContext.GetScopeAsync();

            if (!scope.IsSuccess || scope.Data?.LocationId is not int locationId || scope.Data.CompanyId is not int companyId)
            {
                return Result<IssuedAgentAccessKey>.Fail(scope.Error ?? "Sign in to a location to make a key for it.");
            }

            DateTime now = timeProvider.GetUtcNow().UtcDateTime;

            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            int existing = await ctx.AgentAccessKeys
                .TagWith("How many working AI agent keys the person has, to cap them")
                .TagWithCallSite()
                .CountAsync(x => x.UserId == user.Id && x.IsActive && x.ExpiresUtc > now);

            if (existing >= MaxKeysPerPerson)
            {
                return Result<IssuedAgentAccessKey>.Fail($"You can have up to {MaxKeysPerPerson} keys. Remove one first.");
            }

            string secret = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(SecretBytes));

            AgentAccessKey key = new()
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                CompanyId = companyId,
                LocationId = locationId,
                Name = trimmed,
                SecretHash = Hash(secret),
                SecurityStampHash = Hash(user.SecurityStamp ?? string.Empty),
                IsReadOnly = isReadOnly,
                CreatedUtc = now,
                ExpiresUtc = now.AddDays(validForDays)
            };

            ctx.AgentAccessKeys.Add(key);
            await ctx.SaveChangesAsync();

            logger.LogInformation("{UserId} made AI agent key {KeyId} at location {LocationId} (read only: {IsReadOnly})", user.Id, key.Id, locationId, isReadOnly);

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

    public async Task<Result<AgentIdentity>> ValidateAsync(string? token, CancellationToken cancellationToken = default)
    {
        if (!TryParse(token, out Guid keyId, out string secret))
        {
            return Refuse(null, "malformed");
        }

        // The system factory: nobody is signed in yet, and finding out whose key this is comes first.
        await using ApplicationDbContext ctx = await systemFactory.CreateDbContextAsync(cancellationToken);

        AgentAccessKey? key = await ctx.AgentAccessKeys
            .TagWith("AI agent key by id, to check a request to the MCP server")
            .TagWithCallSite()
            .FirstOrDefaultAsync(x => x.Id == keyId, cancellationToken);

        if (key is null || !Matches(key.SecretHash, secret))
        {
            return Refuse(keyId, "unknown key or wrong secret");
        }

        DateTime now = timeProvider.GetUtcNow().UtcDateTime;

        if (!key.IsActive || key.ExpiresUtc <= now)
        {
            return Refuse(keyId, "revoked or expired");
        }

        UserProfile? user = await userManager.FindByIdAsync(key.UserId);

        if (user is null || await userManager.IsLockedOutAsync(user))
        {
            return Refuse(keyId, "account gone or locked");
        }

        if (!Matches(key.SecurityStampHash, user.SecurityStamp ?? string.Empty))
        {
            return Refuse(keyId, "the account's password or sign-in security changed since the key was made");
        }

        if (!await MayUseAgentsAsync(user))
        {
            return Refuse(keyId, "the account may no longer use AI agents");
        }

        Result<LoginLocationOption> access = await LocationSignInAccess.CheckAsync(userManager, companyLocationService, user, key.LocationId);

        if (!access.IsSuccess || access.Data!.CompanyId != key.CompanyId)
        {
            return Refuse(keyId, "the account can no longer use the key's location");
        }

        if (key.LastUsedUtc is not DateTime last || now - last > LastUsedThrottle)
        {
            key.LastUsedUtc = now;
            await ctx.SaveChangesAsync(cancellationToken);
        }

        return Result<AgentIdentity>.Ok(new AgentIdentity(key.Id, user, key.LocationId, key.CompanyId, key.IsReadOnly));
    }

    private Result<AgentIdentity> Refuse(Guid? keyId, string reason)
    {
        logger.LogWarning("Refused AI agent key {KeyId}: {Reason}", keyId, reason);

        return Result<AgentIdentity>.Fail(InvalidKeyMessage);
    }

    private async Task<bool> MayUseAgentsAsync(UserProfile user) =>
        await userManager.IsInRoleAsync(user, "Admin") || await userManager.IsInRoleAsync(user, AgentAccess.CanUseAiAgents);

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

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static bool Matches(string expectedHash, string value) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expectedHash), Encoding.ASCII.GetBytes(Hash(value)));
}
