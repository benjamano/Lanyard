using System.Security.Cryptography;
using System.Text;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Agents;

// Connects AI apps by OAuth. Every token is 256 random bits, kept as a SHA-256 and looked up on each
// use, so removing a connection or losing a role takes effect on the next request; nothing is encoded
// in a token that could outlive that.
public class AgentConnectionService(
    IDbContextFactory<ApplicationDbContext> factory,
    ISystemDbContextFactory systemFactory,
    AgentKeyRules rules,
    IAgentClientResolver clients,
    TimeProvider timeProvider,
    ILogger<AgentConnectionService> logger) : IAgentConnectionService
{
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan AccessTokenLifetime = TimeSpan.FromHours(1);

    private const int MaxRedirectUris = 10;

    // How long a used refresh token is still recognised as stolen rather than merely unknown.
    private static readonly TimeSpan KeepUsedFor = TimeSpan.FromDays(30);
    private static readonly TimeSpan KeepUnusedRegistrationsFor = TimeSpan.FromDays(90);

    public async Task<Result<AgentConnectPrompt>> CheckRequestAsync(AgentAuthorizeRequest request, string resource, CancellationToken cancellationToken = default)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(cancellationToken);
            Result<(AgentConnectPrompt Prompt, AgentClientInfo Client, AgentAccessKey Key)> check = await CheckAsync(ctx, request, resource, true, cancellationToken);

            return check.IsSuccess ? Result<AgentConnectPrompt>.Ok(check.Data.Prompt) : Result<AgentConnectPrompt>.Fail(check.Error!);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Couldn't check a request to connect an AI app");

            return Result<AgentConnectPrompt>.Fail("Something went wrong. Go back to the app and try again.");
        }
    }

    public async Task<Result<string>> ApproveAsync(AgentAuthorizeRequest request, string resource, bool isReadOnly, CancellationToken cancellationToken = default)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(cancellationToken);
            Result<(AgentConnectPrompt Prompt, AgentClientInfo Client, AgentAccessKey Key)> check = await CheckAsync(ctx, request, resource, isReadOnly, cancellationToken);

            if (!check.IsSuccess)
            {
                return Result<string>.Fail(check.Error!);
            }

            (AgentConnectPrompt prompt, AgentClientInfo client, AgentAccessKey key) = check.Data;
            key.IsReadOnly = isReadOnly || prompt.OnlyReadOnly;
            key.ClientId = request.ClientId;
            key.AppHost = prompt.RedirectHost;
            key.Resource = resource;
            // Until the app exchanges the code it's only as good as the code, so one that never does
            // disappears by itself.
            key.ExpiresUtc = key.CreatedUtc + CodeLifetime;
            ctx.AgentAccessKeys.Add(key);

            (string code, AgentOAuthToken row) = NewToken(key, AgentOAuthTokenKind.Code, key.CreatedUtc, key.ExpiresUtc);
            row.CodeChallenge = request.CodeChallenge;
            row.RedirectUri = request.RedirectUri;
            ctx.AgentOAuthTokens.Add(row);

            if (client.RegistrationId is Guid registrationId)
            {
                AgentOAuthClient? registration = await ctx.AgentOAuthClients
                    .TagWith("The self-registered AI app somebody just agreed to connect, to mark it used")
                    .TagWithCallSite()
                    .FirstOrDefaultAsync(x => x.Id == registrationId, cancellationToken);

                if (registration is not null)
                {
                    registration.UsedUtc ??= key.CreatedUtc;
                }
            }

            await ctx.SaveChangesAsync(cancellationToken);

            logger.LogInformation("{UserId} connected AI app {ClientId} as {KeyId} at location {LocationId} (read only: {IsReadOnly})",
                key.UserId, key.ClientId, key.Id, key.LocationId, key.IsReadOnly);

            return Result<string>.Ok(code);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Couldn't connect an AI app");

            return Result<string>.Fail("Something went wrong. Go back to the app and try again.");
        }
    }

    public async Task<Result<AgentTokens>> ExchangeCodeAsync(
        string? code, string? clientId, string? redirectUri, string? codeVerifier, string resource, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(redirectUri) || string.IsNullOrEmpty(codeVerifier))
        {
            return Result<AgentTokens>.Fail(AgentOAuthErrors.InvalidRequest);
        }

        return await UseOnceAsync(code, AgentOAuthTokenKind.Code, clientId, resource,
            token => string.Equals(token.RedirectUri, redirectUri, StringComparison.Ordinal) && VerifierMatches(token.CodeChallenge, codeVerifier), cancellationToken);
    }

    public async Task<Result<AgentTokens>> RefreshAsync(string? refreshToken, string? clientId, string resource, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(refreshToken) || string.IsNullOrEmpty(clientId))
        {
            return Result<AgentTokens>.Fail(AgentOAuthErrors.InvalidRequest);
        }

        return await UseOnceAsync(refreshToken, AgentOAuthTokenKind.Refresh, clientId, resource, _ => true, cancellationToken);
    }

    public async Task<Result<bool>> RevokeAsync(string? token, string? clientId, CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(clientId))
            {
                return Result<bool>.Fail(AgentOAuthErrors.InvalidRequest);
            }

            await using ApplicationDbContext ctx = await systemFactory.CreateDbContextAsync(cancellationToken);
            AgentOAuthToken? row = await FindAsync(ctx, token, cancellationToken);

            if (row?.Key is AgentAccessKey key && key.ClientId == clientId && key.IsActive)
            {
                await EndAsync(ctx, key, cancellationToken);
                logger.LogInformation("AI app {ClientId} ended its connection {KeyId}", clientId, key.Id);
            }

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Couldn't end an AI app's connection");

            return Result<bool>.Fail(AgentOAuthErrors.ServerError);
        }
    }

    public async Task<Result<RegisteredAgentClient>> RegisterClientAsync(string? name, IReadOnlyList<string>? redirectUris, CancellationToken cancellationToken = default)
    {
        try
        {
            // An app may also give addresses of its own kind (cursor://...) that Lanyard won't send a code
            // to. It's told which ones it can use.
            List<string> allowed = [.. (redirectUris ?? []).Where(AgentRedirectUri.IsAllowed)];

            if (allowed.Count is 0 or > MaxRedirectUris)
            {
                return Result<RegisteredAgentClient>.Fail(AgentOAuthErrors.InvalidRedirectUri);
            }

            DateTime now = timeProvider.GetUtcNow().UtcDateTime;

            await using ApplicationDbContext ctx = await systemFactory.CreateDbContextAsync(cancellationToken);

            AgentOAuthClient client = new()
            {
                Id = Guid.NewGuid(),
                Name = AgentClientResolver.CleanName(name, new Uri(allowed[0]).Host),
                RedirectUris = allowed,
                CreatedUtc = now
            };

            ctx.AgentOAuthClients.Add(client);
            await ctx.SaveChangesAsync(cancellationToken);

            // Anyone can register, so what nobody went on to use is cleared out as new ones arrive.
            DateTime unusedSince = now - KeepUnusedRegistrationsFor;
            await TidyAsync(x => x.AgentOAuthClients
                .TagWith("Self-registered AI apps nobody connected within 90 days, to delete them")
                .TagWithCallSite()
                .Where(c => c.UsedUtc == null && c.CreatedUtc < unusedSince)
                .OrderBy(c => c.CreatedUtc)
                .Take(100)
                .ToListAsync(cancellationToken), cancellationToken);

            return Result<RegisteredAgentClient>.Ok(new RegisteredAgentClient(client.Id.ToString("N"), client.Name, client.RedirectUris, now));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Couldn't register an AI app");

            return Result<RegisteredAgentClient>.Fail(AgentOAuthErrors.ServerError);
        }
    }

    // The person first: nothing is looked up or fetched for somebody who can't connect an app anyway.
    private async Task<Result<(AgentConnectPrompt Prompt, AgentClientInfo Client, AgentAccessKey Key)>> CheckAsync(
        ApplicationDbContext ctx, AgentAuthorizeRequest request, string resource, bool isReadOnly, CancellationToken cancellationToken)
    {
        static Result<(AgentConnectPrompt, AgentClientInfo, AgentAccessKey)> Fail(string error) => Result<(AgentConnectPrompt, AgentClientInfo, AgentAccessKey)>.Fail(error);

        Result<AgentAccessKey> key = await rules.PrepareMyKeyAsync(ctx, string.Empty, isReadOnly, cancellationToken);

        if (!key.IsSuccess)
        {
            return Fail(key.Error!);
        }

        Result<AgentClientInfo> client = await clients.ResolveAsync(request.ClientId, new Uri(resource).Host, cancellationToken);

        if (!client.IsSuccess)
        {
            return Fail("Lanyard couldn't check which app this is. Go back to the app and try again.");
        }

        if (!AgentRedirectUri.IsAllowed(request.RedirectUri) || !client.Data!.RedirectUris.Any(x => AgentRedirectUri.Matches(x, request.RedirectUri)))
        {
            logger.LogWarning("AI app {ClientId} asked for a return address it hasn't registered", request.ClientId);

            return Fail("This app asked to be sent to an address it hasn't registered, so it can't be connected.");
        }

        // PKCE is what ties the code to the app that asked, as these apps have no secret.
        if (request.ResponseType != "code" || request.CodeChallengeMethod != "S256" || !IsChallenge(request.CodeChallenge)
            || (!string.IsNullOrEmpty(request.Resource) && !IsResource(request.Resource, resource)))
        {
            logger.LogWarning("AI app {ClientId} sent a sign-in request Lanyard doesn't support", request.ClientId);

            return Fail("This app asked to connect in a way Lanyard doesn't support.");
        }

        key.Data!.Name = client.Data.Name;

        AgentConnectPrompt prompt = new(client.Data.Name, client.Data.RegistrationId is null ? new Uri(request.ClientId!).Host : null, new Uri(request.RedirectUri).Host,
            AgentRedirectUri.IsLoopback(request.RedirectUri), !AsksToMakeChanges(request.Scope));

        return Result<(AgentConnectPrompt, AgentClientInfo, AgentAccessKey)>.Ok((prompt, client.Data, key.Data));
    }

    // Swaps a code or refresh token for new tokens. It works once: a second use means a copy is about,
    // and as there's no telling who has it, the whole connection ends.
    private async Task<Result<AgentTokens>> UseOnceAsync(
        string token, AgentOAuthTokenKind kind, string clientId, string resource, Func<AgentOAuthToken, bool> isProven, CancellationToken cancellationToken)
    {
        try
        {
            await using ApplicationDbContext ctx = await systemFactory.CreateDbContextAsync(cancellationToken);
            AgentOAuthToken? row = await FindAsync(ctx, token, cancellationToken);
            DateTime now = timeProvider.GetUtcNow().UtcDateTime;

            if (row?.Key is not AgentAccessKey key || row.Kind != kind || key.ClientId != clientId || key.Resource != resource)
            {
                return Refuse(row?.KeyId, "unknown token, or sent by another app or to another address");
            }

            if (row.UsedUtc is not null)
            {
                await EndAsync(ctx, key, cancellationToken);

                return Refuse(key.Id, "a token was used twice, so the connection was ended");
            }

            if (row.ExpiresUtc <= now || !isProven(row))
            {
                return Refuse(key.Id, "expired, or the return address or code verifier was wrong");
            }

            Result<UserProfile> owner = await rules.CheckStillAllowedAsync(key);

            if (!owner.IsSuccess)
            {
                return Refuse(key.Id, owner.Error!);
            }

            row.UsedUtc = now;

            if (kind == AgentOAuthTokenKind.Code)
            {
                key.ExpiresUtc = key.CreatedUtc.AddDays(AgentAccessKeyService.MaxValidForDays);
            }

            DateTime accessExpires = now + AccessTokenLifetime < key.ExpiresUtc ? now + AccessTokenLifetime : key.ExpiresUtc;
            (string access, AgentOAuthToken accessRow) = NewToken(key, AgentOAuthTokenKind.Access, now, accessExpires);
            (string refresh, AgentOAuthToken refreshRow) = NewToken(key, AgentOAuthTokenKind.Refresh, now, key.ExpiresUtc);
            ctx.AgentOAuthTokens.AddRange(accessRow, refreshRow);

            try
            {
                await ctx.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Two requests with the same token at the same moment.
                await using ApplicationDbContext fresh = await systemFactory.CreateDbContextAsync(cancellationToken);
                AgentAccessKey? current = await fresh.AgentAccessKeys
                    .TagWith("The AI app connection whose token was just used twice at once, to end it")
                    .TagWithCallSite()
                    .FirstOrDefaultAsync(x => x.Id == key.Id, cancellationToken);

                if (current is not null)
                {
                    await EndAsync(fresh, current, cancellationToken);
                }

                return Refuse(key.Id, "a token was used twice at once, so the connection was ended");
            }

            DateTime forgetUsedBefore = now - KeepUsedFor;
            await TidyAsync(x => x.AgentOAuthTokens
                .TagWith("A connected AI app's finished tokens, to delete now it has new ones")
                .TagWithCallSite()
                .Where(t => t.KeyId == key.Id && (t.ExpiresUtc < now || t.UsedUtc < forgetUsedBefore))
                .ToListAsync(cancellationToken), cancellationToken);

            return Result<AgentTokens>.Ok(new AgentTokens(access, refresh, (int)(accessExpires - now).TotalSeconds, key.IsReadOnly));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Couldn't give an AI app its tokens");

            return Result<AgentTokens>.Fail(AgentOAuthErrors.ServerError);
        }
    }

    private static Task<AgentOAuthToken?> FindAsync(ApplicationDbContext ctx, string token, CancellationToken cancellationToken)
    {
        string hash = AgentKeyRules.Hash(token);

        return ctx.AgentOAuthTokens
            .TagWith("An AI app's code or token by its hash, with the connection it belongs to")
            .TagWithCallSite()
            .Include(x => x.Key)
            .FirstOrDefaultAsync(x => x.TokenHash == hash, cancellationToken);
    }

    // Clearing up must never cost the caller the answer it already has, so it's saved on its own and a
    // failure (two requests clearing the same rows, say) is left for next time.
    private async Task TidyAsync<T>(Func<ApplicationDbContext, Task<List<T>>> findFinished, CancellationToken cancellationToken) where T : class
    {
        try
        {
            await using ApplicationDbContext ctx = await systemFactory.CreateDbContextAsync(cancellationToken);
            ctx.RemoveRange(await findFinished(ctx));
            await ctx.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Couldn't clear up old AI app rows: {Error}", ex.Message);
        }
    }

    private async Task EndAsync(ApplicationDbContext ctx, AgentAccessKey key, CancellationToken cancellationToken)
    {
        key.IsActive = false;
        key.RevokedUtc ??= timeProvider.GetUtcNow().UtcDateTime;
        await ctx.SaveChangesAsync(cancellationToken);
    }

    private Result<AgentTokens> Refuse(Guid? keyId, string reason)
    {
        logger.LogWarning("Refused tokens to AI app connection {KeyId}: {Reason}", keyId, reason);

        return Result<AgentTokens>.Fail(AgentOAuthErrors.InvalidGrant);
    }

    private static (string Token, AgentOAuthToken Row) NewToken(AgentAccessKey key, AgentOAuthTokenKind kind, DateTime now, DateTime expires)
    {
        string token = $"{(kind == AgentOAuthTokenKind.Access ? AgentAccess.AppTokenPrefix : AgentAccess.AppSecretPrefix)}.{AgentKeyRules.NewSecret()}";

        return (token, new AgentOAuthToken { Id = Guid.NewGuid(), KeyId = key.Id, Kind = kind, TokenHash = AgentKeyRules.Hash(token), CreatedUtc = now, ExpiresUtc = expires });
    }

    // Nothing asked for means whatever the person allows. Names Lanyard doesn't know are ignored.
    private static bool AsksToMakeChanges(string? scope)
    {
        string[] asked = (scope ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);

        return asked.Contains(AgentAccess.WriteScope) || !asked.Contains(AgentAccess.ReadScope);
    }

    // The same address however its host is written, with or without a trailing slash.
    public static bool IsResource(string asked, string resource) =>
        Uri.TryCreate(asked, UriKind.Absolute, out Uri? uri) && uri.Query.Length == 0 && uri.Fragment.Length == 0 && uri.UserInfo.Length == 0
        && uri.AbsoluteUri.TrimEnd('/') == resource;

    // A SHA-256 as base64url: 43 characters.
    private static bool IsChallenge(string? value) => value?.Length == 43 && value.All(x => char.IsAsciiLetterOrDigit(x) || x is '-' or '_');

    private static bool VerifierMatches(string? challenge, string verifier) =>
        challenge is not null && verifier.Length is >= 43 and <= 128
        && CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(challenge), Encoding.ASCII.GetBytes(WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))));
}
