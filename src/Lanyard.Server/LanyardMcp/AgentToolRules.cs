using System.Security.Claims;
using Lanyard.Application.Services.Agents;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Features;
using Lanyard.Infrastructure.Enum;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp;

// The checks every tool goes through on top of its own [Authorize]: read-only keys, features that
// are switched off, and a company that requires two-factor. Listing and calling use the same rule,
// so an agent isn't offered a tool that would refuse it.
public static class AgentToolRules
{
    public static McpRequestHandler<ListToolsRequestParams, ListToolsResult> FilterList(McpRequestHandler<ListToolsRequestParams, ListToolsResult> next) =>
        async (context, cancellationToken) =>
        {
            ListToolsResult result = await next(context, cancellationToken);
            McpServerPrimitiveCollection<McpServerTool>? tools = context.Server.ServerOptions.ToolCollection;
            List<Tool> allowed = [];

            foreach (Tool listed in result.Tools)
            {
                if (tools is not null
                    && tools.TryGetPrimitive(listed.Name, out McpServerTool? tool)
                    && await GetRefusalAsync(tool, context.User, context.Services) is null)
                {
                    allowed.Add(listed);
                }
            }

            result.Tools = allowed;

            return result;
        };

    public static McpRequestHandler<CallToolRequestParams, CallToolResult> FilterCall(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (context, cancellationToken) =>
        {
            ILogger logger = context.Services!.GetRequiredService<ILoggerFactory>().CreateLogger("Lanyard.Mcp.Tools");
            string? userId = context.User?.FindFirstValue(ClaimTypes.NameIdentifier);
            string? keyId = context.User?.FindFirstValue(AgentAccess.KeyIdClaim);
            string? toolName = context.Params?.Name;

            string? refusal = context.MatchedPrimitive is McpServerTool tool
                ? await GetRefusalAsync(tool, context.User, context.Services)
                : "There is no such tool.";

            if (refusal is not null)
            {
                logger.LogWarning("Refused agent tool {Tool} for {UserId} with key {KeyId}: {Reason}", toolName, userId, keyId, refusal);

                throw new McpException(refusal);
            }

            CallToolResult result = await next(context, cancellationToken);

            // Never the arguments: they can hold a parent's or child's details.
            logger.LogInformation("Agent tool {Tool} run for {UserId} with key {KeyId} (error: {IsError})", toolName, userId, keyId, result.IsError == true);

            return result;
        };

    private static async Task<string?> GetRefusalAsync(McpServerTool tool, ClaimsPrincipal? user, IServiceProvider? services)
    {
        if (user?.Identity?.IsAuthenticated != true || services is null)
        {
            return "You're not signed in.";
        }

        if (user.HasClaim(AgentAccess.ReadOnlyClaim, "true") && tool.ProtocolTool.Annotations?.ReadOnlyHint != true)
        {
            return "This access key is read only, so it can't make changes.";
        }

        if (await services.GetRequiredService<ITwoFactorPolicyService>().IsSetupRequiredForCurrentUserAsync())
        {
            return "Your company requires two-factor authentication. Set it up in Lanyard first.";
        }

        foreach (RequiresFeatureAttribute required in tool.Metadata.OfType<RequiresFeatureAttribute>())
        {
            CompanyFeature feature = required.Feature;

            if (!await services.GetRequiredService<ICompanyFeatureService>().IsEnabledForCurrentUserAsync(feature))
            {
                return $"{feature} isn't switched on at this location.";
            }
        }

        return null;
    }
}
