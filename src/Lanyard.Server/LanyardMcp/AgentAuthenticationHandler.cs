using System.Security.Claims;
using System.Text.Encodings.Web;
using Lanyard.Application.Services.Agents;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Lanyard.Mcp;

// Signs an MCP request in as the key's owner, at the key's location, with the roles they hold now.
//
// Lanyard's services ask Blazor's AuthenticationStateProvider who is calling, and TenantContext
// treats "nobody" as the system, which sees every company. So the owner is put there as well as on
// HttpContext.User: without it the tools would either fail or run unfiltered.
public class AgentAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory loggerFactory,
    UrlEncoder encoder,
    IAgentAccessKeyService keyService,
    IUserClaimsPrincipalFactory<UserProfile> principalFactory,
    AuthenticationStateProvider authenticationStateProvider) : AuthenticationHandler<AuthenticationSchemeOptions>(options, loggerFactory, encoder)
{
    private const string BearerPrefix = "Bearer ";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string authorization = Request.Headers.Authorization.ToString();

        if (!authorization.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }

        // A browser cookie sent alongside the key must not decide what the key can reach: the checks
        // below run as nobody, as they do at sign-in.
        Context.User = new ClaimsPrincipal(new ClaimsIdentity());

        Result<AgentIdentity> result = await keyService.ValidateAsync(authorization[BearerPrefix.Length..], Context.RequestAborted);

        if (!result.IsSuccess || result.Data is null)
        {
            return AuthenticateResult.Fail(AgentAccessKeyService.InvalidKeyMessage);
        }

        AgentIdentity agent = result.Data;
        ClaimsPrincipal principal = await principalFactory.CreateAsync(agent.User);
        ClaimsIdentity identity = (ClaimsIdentity)principal.Identity!;

        identity.AddClaim(new Claim(LocationClaimTypes.LocationId, agent.LocationId.ToString()));
        identity.AddClaim(new Claim(LocationClaimTypes.CompanyId, agent.CompanyId.ToString()));
        identity.AddClaim(new Claim(AgentAccess.KeyIdClaim, agent.KeyId.ToString()));

        if (agent.IsReadOnly)
        {
            identity.AddClaim(new Claim(AgentAccess.ReadOnlyClaim, "true"));
        }

        if (authenticationStateProvider is not IHostEnvironmentAuthenticationStateProvider host)
        {
            throw new InvalidOperationException("The authentication state provider can't be given the agent's user.");
        }

        host.SetAuthenticationState(Task.FromResult(new AuthenticationState(principal)));

        return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        DisableStatusCodePages();
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.Append(HeaderNames.WWWAuthenticate, "Bearer");

        return Task.CompletedTask;
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        DisableStatusCodePages();

        return base.HandleForbiddenAsync(properties);
    }

    // Agents need the bare status code, not the "not found" page.
    private void DisableStatusCodePages()
    {
        if (Context.Features.Get<IStatusCodePagesFeature>() is IStatusCodePagesFeature pages)
        {
            pages.Enabled = false;
        }
    }
}
