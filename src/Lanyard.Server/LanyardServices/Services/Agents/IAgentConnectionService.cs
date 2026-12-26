using Lanyard.Infrastructure.DTO;

namespace Lanyard.Application.Services.Agents;

// What an app asks for when it sends someone to Lanyard's sign-in. All of it comes from the app's
// link, so none of it is trusted until CheckRequestAsync has been through it.
public record AgentAuthorizeRequest(
    string? ResponseType, string? ClientId, string? RedirectUri, string? CodeChallenge, string? CodeChallengeMethod, string? Scope, string? State, string? Resource);

// What the person is shown before they decide. AppSite is the site that vouches for the app's name, or
// null for an app that only said its own name. OnlyReadOnly: the app didn't ask to make changes.
public record AgentConnectPrompt(string AppName, string? AppSite, string RedirectHost, bool IsOnThisComputer, bool OnlyReadOnly);

public record AgentTokens(string AccessToken, string RefreshToken, int ExpiresInSeconds, bool IsReadOnly);

public record RegisteredAgentClient(string ClientId, string Name, List<string> RedirectUris, DateTime CreatedUtc);

// Connecting an AI app by signing in with Lanyard (OAuth 2.1), for apps that can't send an access key.
// A connected app is an AgentAccessKey without a secret, so everything that limits or ends a key
// limits and ends it too.
//
// resource is this server's own MCP address. Where the caller is an app rather than a person, a
// failure's Error is one of AgentOAuthErrors, for the app to read.
public interface IAgentConnectionService
{
    // Whether the signed-in person can be asked about this. On failure the app is not to be sent
    // anything: either it or its return address can't be trusted.
    Task<Result<AgentConnectPrompt>> CheckRequestAsync(AgentAuthorizeRequest request, string resource, CancellationToken cancellationToken = default);

    // The signed-in person agreed. Gives the one-time code to send back to the app.
    Task<Result<string>> ApproveAsync(AgentAuthorizeRequest request, string resource, bool isReadOnly, CancellationToken cancellationToken = default);

    // Both must run before the request has a signed-in user (see LocationSignInAccess).
    Task<Result<AgentTokens>> ExchangeCodeAsync(string? code, string? clientId, string? redirectUri, string? codeVerifier, string resource, CancellationToken cancellationToken = default);
    Task<Result<AgentTokens>> RefreshAsync(string? refreshToken, string? clientId, string resource, CancellationToken cancellationToken = default);

    // Ends the whole connection, whichever of its tokens is given. An unknown token is not an error.
    Task<Result<bool>> RevokeAsync(string? token, string? clientId, CancellationToken cancellationToken = default);

    Task<Result<RegisteredAgentClient>> RegisterClientAsync(string? name, IReadOnlyList<string>? redirectUris, CancellationToken cancellationToken = default);
}

public static class AgentOAuthErrors
{
    public const string InvalidRequest = "invalid_request";
    public const string InvalidClient = "invalid_client";
    public const string InvalidGrant = "invalid_grant";
    public const string InvalidTarget = "invalid_target";
    public const string InvalidRedirectUri = "invalid_redirect_uri";
    public const string InvalidClientMetadata = "invalid_client_metadata";
    public const string UnsupportedGrantType = "unsupported_grant_type";
    public const string ServerError = "server_error";
}
