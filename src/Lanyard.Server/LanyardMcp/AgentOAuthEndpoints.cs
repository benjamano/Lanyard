using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using System.Text.Json;
using Lanyard.Application.Services.Agents;
using Lanyard.Application.Services.Authentication;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace Lanyard.Mcp;

// The OAuth 2.1 side of the MCP server, for apps that sign the person in rather than taking a key.
// Follows the MCP authorization specification of 2026-07-28. The page that asks the person is
// ConnectApp.razor in the app, at AuthorizePath; its form posts to ConsentPath here.
public static class AgentOAuthEndpoints
{
    public const string Root = "/oauth";
    public const string AuthorizePath = Root + "/authorize";
    public const string ConsentPath = Root + "/consent";
    private const string TokenPath = Root + "/token";
    private const string RegisterPath = Root + "/register";
    private const string RevokePath = Root + "/revoke";
    private const string ResourceMetadataPath = "/.well-known/oauth-protected-resource";
    private const string ServerMetadataPath = "/.well-known/oauth-authorization-server";

    private const int MaxBodyBytes = 32 * 1024;

    // This server as apps know it: scheme and host as the request came in, lower case, no default port.
    // Taken from the request, not a setting, because an app requires it to match the address the person
    // typed. A token is tied to it, so one is no use at another address of the same database.
    public static string Issuer(HttpRequest request) => new Uri($"{request.Scheme}://{request.Host}").GetLeftPart(UriPartial.Authority);

    public static string Resource(HttpRequest request) => Issuer(request) + McpServiceCollectionExtensions.Path;

    public static string ResourceMetadataAddress(HttpRequest request) => Issuer(request) + ResourceMetadataPath + McpServiceCollectionExtensions.Path;

    // Nothing may show the page inside its own, where a click could be stolen, and the request in its
    // address isn't kept or passed on.
    public static void ProtectConnectPage(HttpResponse response)
    {
        response.Headers.XFrameOptions = "DENY";
        response.Headers.ContentSecurityPolicy = response.Headers.ContentSecurityPolicy.ToString().Replace("frame-ancestors 'self'", "frame-ancestors 'none'");
        response.Headers[ReferrerPolicyHeader] = "same-origin";
        response.Headers.CacheControl = "no-store";
    }

    private const string ReferrerPolicyHeader = "Referrer-Policy";

    public static AgentAuthorizeRequest ReadRequest(Func<string, string?> value) => new(
        value("response_type"), value("client_id"), value("redirect_uri"), value("code_challenge"), value("code_challenge_method"), value("scope"), value("state"), value("resource"));

    // The same request again as name and value pairs, for the form's hidden fields and for going back
    // to the page.
    public static IEnumerable<KeyValuePair<string, string?>> WriteRequest(AgentAuthorizeRequest request) =>
        new Dictionary<string, string?>
        {
            ["response_type"] = request.ResponseType,
            ["client_id"] = request.ClientId,
            ["redirect_uri"] = request.RedirectUri,
            ["code_challenge"] = request.CodeChallenge,
            ["code_challenge_method"] = request.CodeChallengeMethod,
            ["scope"] = request.Scope,
            ["state"] = request.State,
            ["resource"] = request.Resource
        }.Where(x => x.Value is not null);

    public static void MapAgentOAuth(this IEndpointRouteBuilder endpoints)
    {
        RouteGroupBuilder open = endpoints.MapGroup(string.Empty).AllowAnonymous().RequireRateLimiting(McpServiceCollectionExtensions.OAuthRateLimitPolicy);

        open.MapGet(ResourceMetadataPath, ResourceMetadata);
        open.MapGet(ResourceMetadataPath + McpServiceCollectionExtensions.Path, ResourceMetadata);
        open.MapGet(ServerMetadataPath, ServerMetadata);
        open.MapPost(TokenPath, TokenAsync);
        open.MapPost(RevokePath, RevokeAsync);
        open.MapPost(RegisterPath, RegisterAsync);

        // Checks who it is itself: being sent to sign in from here would lose what the app asked for.
        open.MapPost(ConsentPath, ConsentAsync);
    }

    private static IResult ResourceMetadata(HttpRequest request) => Fresh(request.HttpContext, new
    {
        resource = Resource(request),
        authorization_servers = new[] { Issuer(request) },
        scopes_supported = new[] { AgentAccess.ReadScope, AgentAccess.WriteScope },
        bearer_methods_supported = new[] { "header" },
        resource_name = "Lanyard"
    });

    private static IResult ServerMetadata(HttpRequest request)
    {
        string issuer = Issuer(request);

        return Fresh(request.HttpContext, new
        {
            issuer,
            authorization_endpoint = issuer + AuthorizePath,
            token_endpoint = issuer + TokenPath,
            registration_endpoint = issuer + RegisterPath,
            revocation_endpoint = issuer + RevokePath,
            scopes_supported = new[] { AgentAccess.ReadScope, AgentAccess.WriteScope },
            response_types_supported = new[] { "code" },
            response_modes_supported = new[] { "query" },
            grant_types_supported = new[] { "authorization_code", "refresh_token" },
            token_endpoint_auth_methods_supported = new[] { "none" },
            revocation_endpoint_auth_methods_supported = new[] { "none" },
            code_challenge_methods_supported = new[] { "S256" },
            client_id_metadata_document_supported = true,
            authorization_response_iss_parameter_supported = true
        });
    }

    // The person's answer. Everything about the request is checked again: the fields come back from the
    // browser.
    private static async Task<IResult> ConsentAsync(
        HttpContext context, IAntiforgery antiforgery, IAgentConnectionService connections, ITwoFactorPolicyService twoFactor,
        SignInManager<UserProfile> signIn, AuthenticationStateProvider authenticationState)
    {
        if (!TryReadForm(await ReadFormAsync(context), out Func<string, string?>? value))
        {
            return Results.StatusCode(StatusCodes.Status400BadRequest);
        }

        AgentAuthorizeRequest request = ReadRequest(value);
        IResult askAgain = Results.LocalRedirect(QueryHelpers.AddQueryString(AuthorizePath, WriteRequest(request)));

        // Lanyard's own cookie, like any page: a key or an app's token isn't looked at here. Signed out
        // since the page opened, or no longer allowed: the page asks them to sign in, or says so.
        if (!AgentAccess.Roles.Split(',').Any(context.User.IsInRole))
        {
            return askAgain;
        }

        if (!await antiforgery.IsRequestValidAsync(context))
        {
            return Results.StatusCode(StatusCodes.Status400BadRequest);
        }

        // Services ask this who is calling (see AgentAuthenticationHandler).
        ((IHostEnvironmentAuthenticationStateProvider)authenticationState).SetAuthenticationState(Task.FromResult(new AuthenticationState(context.User)));

        string resource = Resource(context.Request);

        // A session is only checked against the account every half hour. That's too long here: a
        // connection made just after a password change would outlive it.
        if (await signIn.ValidateSecurityStampAsync(context.User) is null)
        {
            await signIn.SignOutAsync();

            return askAgain;
        }

        // The page says why in both of these cases, or asks for two-factor to be set up.
        if (await twoFactor.IsSetupRequiredForCurrentUserAsync() || !(await connections.CheckRequestAsync(request, resource, context.RequestAborted)).IsSuccess)
        {
            return askAgain;
        }

        if (value("decision") != "connect")
        {
            return BackToApp(context, request, "error", "access_denied");
        }

        // Read only unless the other choice was clearly made.
        Result<string> code = await connections.ApproveAsync(request, resource, value("access") != AgentAccess.WriteScope, context.RequestAborted);

        return code.IsSuccess ? BackToApp(context, request, "code", code.Data!) : BackToApp(context, request, "error", AgentOAuthErrors.ServerError);
    }

    // Only for a request CheckRequestAsync has passed: it's what makes the address safe to go to.
    private static IResult BackToApp(HttpContext context, AgentAuthorizeRequest request, string name, string value)
    {
        Dictionary<string, string?> answer = new() { [name] = value, ["iss"] = Issuer(context.Request) };

        if (request.State is not null)
        {
            answer["state"] = request.State;
        }

        return Results.Redirect(QueryHelpers.AddQueryString(request.RedirectUri!, answer));
    }

    private static async Task<IResult> TokenAsync(HttpContext context, IAgentConnectionService connections)
    {
        // A browser's cookie must not decide what is checked: it runs as nobody, like sign-in.
        context.User = new ClaimsPrincipal(new ClaimsIdentity());

        if (!TryReadForm(await ReadFormAsync(context), out Func<string, string?>? value))
        {
            return Error(context, AgentOAuthErrors.InvalidRequest);
        }

        string resource = Resource(context.Request);

        if (value("resource") is string asked && !AgentConnectionService.IsResource(asked, resource))
        {
            return Error(context, AgentOAuthErrors.InvalidTarget);
        }

        Result<AgentTokens> tokens = value("grant_type") switch
        {
            "authorization_code" => await connections.ExchangeCodeAsync(value("code"), value("client_id"), value("redirect_uri"), value("code_verifier"), resource, context.RequestAborted),
            "refresh_token" => await connections.RefreshAsync(value("refresh_token"), value("client_id"), resource, context.RequestAborted),
            null => Result<AgentTokens>.Fail(AgentOAuthErrors.InvalidRequest),
            _ => Result<AgentTokens>.Fail(AgentOAuthErrors.UnsupportedGrantType)
        };

        if (!tokens.IsSuccess)
        {
            return Error(context, tokens.Error!);
        }

        AgentTokens issued = tokens.Data!;

        return Fresh(context, new
        {
            access_token = issued.AccessToken,
            token_type = "Bearer",
            expires_in = issued.ExpiresInSeconds,
            refresh_token = issued.RefreshToken,
            scope = issued.IsReadOnly ? AgentAccess.ReadScope : $"{AgentAccess.ReadScope} {AgentAccess.WriteScope}"
        });
    }

    private static async Task<IResult> RevokeAsync(HttpContext context, IAgentConnectionService connections)
    {
        if (!TryReadForm(await ReadFormAsync(context), out Func<string, string?>? value))
        {
            return Error(context, AgentOAuthErrors.InvalidRequest);
        }

        Result<bool> revoked = await connections.RevokeAsync(value("token"), value("client_id"), context.RequestAborted);

        return revoked.IsSuccess ? Results.Ok() : Error(context, revoked.Error!);
    }

    private static async Task<IResult> RegisterAsync(HttpContext context, IAgentConnectionService connections)
    {
        LimitBody(context);
        string? name = null;
        List<string>? redirectUris = null;

        try
        {
            using JsonDocument body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);

            if (body.RootElement.TryGetProperty("client_name", out JsonElement given) && given.ValueKind == JsonValueKind.String)
            {
                name = given.GetString();
            }

            if (body.RootElement.TryGetProperty("redirect_uris", out JsonElement uris) && uris.ValueKind == JsonValueKind.Array)
            {
                redirectUris = [.. uris.EnumerateArray().Select(x => x.GetString() ?? string.Empty)];
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or BadHttpRequestException)
        {
            return Error(context, AgentOAuthErrors.InvalidClientMetadata);
        }

        Result<RegisteredAgentClient> registered = await connections.RegisterClientAsync(name, redirectUris, context.RequestAborted);

        if (!registered.IsSuccess)
        {
            return Error(context, registered.Error!);
        }

        // No secret whatever was asked for: every app here proves itself with PKCE.
        return Fresh(context, new
        {
            client_id = registered.Data!.ClientId,
            client_id_issued_at = new DateTimeOffset(registered.Data.CreatedUtc).ToUnixTimeSeconds(),
            client_name = registered.Data.Name,
            redirect_uris = registered.Data.RedirectUris,
            grant_types = new[] { "authorization_code", "refresh_token" },
            response_types = new[] { "code" },
            token_endpoint_auth_method = "none"
        }, StatusCodes.Status201Created);
    }

    private static IResult Error(HttpContext context, string error) =>
        Fresh(context, new { error }, error == AgentOAuthErrors.ServerError ? StatusCodes.Status500InternalServerError : StatusCodes.Status400BadRequest);

    private static IResult Fresh(HttpContext context, object body, int status = StatusCodes.Status200OK)
    {
        context.Response.Headers[HeaderNames.CacheControl] = "no-store";

        return Results.Json(body, statusCode: status);
    }

    private static void LimitBody(HttpContext context)
    {
        if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = MaxBodyBytes;
        }
    }

    private static async Task<IFormCollection?> ReadFormAsync(HttpContext context)
    {
        LimitBody(context);

        try
        {
            return context.Request.HasFormContentType ? await context.Request.ReadFormAsync(context.RequestAborted) : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException)
        {
            return null;
        }
    }

    // A field given twice is refused rather than one of them picked (OAuth 2.1 3.1).
    private static bool TryReadForm(IFormCollection? form, [NotNullWhen(true)] out Func<string, string?>? value)
    {
        value = form is null || form.Any(x => x.Value.Count > 1) ? null : name => form[name] is [string given] && given.Length > 0 ? given : null;

        return value is not null;
    }
}
