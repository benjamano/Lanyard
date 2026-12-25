using System.Security.Cryptography;
using System.Text;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Demo;
using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Lanyard.Application.Services.Agents;

// Who may have an AI agent key and when one stops working. Shared by keys and connected apps, so the
// two can't drift apart.
public class AgentKeyRules(
    UserManager<UserProfile> userManager,
    ICurrentUserAccessor currentUser,
    ICurrentLocationContext locationContext,
    ICompanyLocationService companyLocationService,
    IDemoGuard demoGuard,
    TimeProvider timeProvider)
{
    public const int MaxKeysPerPerson = 10;

    private const int SecretBytes = 32;

    // A key for the signed-in person at the location they're signed in to, not yet saved. The caller
    // sets when it expires and what it's opened with.
    public async Task<Result<AgentAccessKey>> PrepareMyKeyAsync(ApplicationDbContext ctx, string name, bool isReadOnly, CancellationToken cancellationToken = default)
    {
        // Everyone shares the demo accounts, so a key made there would work for strangers.
        if (await demoGuard.IsDemoSessionAsync())
        {
            return Result<AgentAccessKey>.Fail(DemoGuard.NotInDemoMessage);
        }

        Result<string> userId = await currentUser.GetCurrentUserIdAsync();
        UserProfile? user = userId.IsSuccess ? await userManager.FindByIdAsync(userId.Data!) : null;

        if (user is null)
        {
            return Result<AgentAccessKey>.Fail("Please sign in again.");
        }

        if (!await MayUseAgentsAsync(user))
        {
            return Result<AgentAccessKey>.Fail("Your account isn't allowed to use AI agents.");
        }

        Result<LocationScope> scope = await locationContext.GetScopeAsync();

        if (!scope.IsSuccess || scope.Data?.LocationId is not int locationId || scope.Data.CompanyId is not int companyId)
        {
            return Result<AgentAccessKey>.Fail(scope.Error ?? "Sign in to a location to use an AI agent there.");
        }

        DateTime now = timeProvider.GetUtcNow().UtcDateTime;

        int existing = await ctx.AgentAccessKeys
            .TagWith("How many working AI agent keys and apps the person has, to cap them")
            .TagWithCallSite()
            .CountAsync(x => x.UserId == user.Id && x.IsActive && x.ExpiresUtc > now, cancellationToken);

        if (existing >= MaxKeysPerPerson)
        {
            return Result<AgentAccessKey>.Fail($"You can have up to {MaxKeysPerPerson} keys and connected apps. Remove one on your account page first.");
        }

        return Result<AgentAccessKey>.Ok(new AgentAccessKey
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            CompanyId = companyId,
            LocationId = locationId,
            Name = name,
            SecurityStampHash = Hash(user.SecurityStamp ?? string.Empty),
            IsReadOnly = isReadOnly,
            CreatedUtc = now
        });
    }

    // Everything about a key and its owner that could have changed since it was made. Error is for the
    // log, not for whoever sent the key. Must run before the request has a signed-in user (see
    // LocationSignInAccess).
    public async Task<Result<UserProfile>> CheckStillAllowedAsync(AgentAccessKey key)
    {
        if (!key.IsActive || key.ExpiresUtc <= timeProvider.GetUtcNow().UtcDateTime)
        {
            return Result<UserProfile>.Fail("revoked or expired");
        }

        UserProfile? user = await userManager.FindByIdAsync(key.UserId);

        if (user is null || await userManager.IsLockedOutAsync(user))
        {
            return Result<UserProfile>.Fail("account gone or locked");
        }

        if (!Matches(key.SecurityStampHash, user.SecurityStamp ?? string.Empty))
        {
            return Result<UserProfile>.Fail("the account's password or sign-in security changed since the key was made");
        }

        if (!await MayUseAgentsAsync(user))
        {
            return Result<UserProfile>.Fail("the account may no longer use AI agents");
        }

        Result<LoginLocationOption> access = await LocationSignInAccess.CheckAsync(userManager, companyLocationService, user, key.LocationId);

        return access.IsSuccess && access.Data!.CompanyId == key.CompanyId
            ? Result<UserProfile>.Ok(user)
            : Result<UserProfile>.Fail("the account can no longer use the key's location");
    }

    public static string NewSecret() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(SecretBytes));

    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static bool Matches(string expectedHash, string value) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expectedHash), Encoding.ASCII.GetBytes(Hash(value)));

    private async Task<bool> MayUseAgentsAsync(UserProfile user) =>
        await userManager.IsInRoleAsync(user, "Admin") || await userManager.IsInRoleAsync(user, AgentAccess.CanUseAiAgents);
}
