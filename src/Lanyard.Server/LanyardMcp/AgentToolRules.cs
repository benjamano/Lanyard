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

            if (tools is null || await GetPersonRefusalAsync(context.User, context.Services) is not null)
            {
                result.Tools = allowed;

                return result;
            }

            // Asked once per feature, not once per tool.
            Dictionary<CompanyFeature, bool> features = [];

            foreach (Tool listed in result.Tools)
            {
                if (tools.TryGetPrimitive(listed.Name, out McpServerTool? tool)
                    && await GetToolRefusalAsync(tool, context.User!, context.Services!, features) is null)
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
                ? await GetPersonRefusalAsync(context.User, context.Services) ?? await GetToolRefusalAsync(tool, context.User!, context.Services!, [])
                : "There is no such tool.";

            if (refusal is not null)
            {
                logger.LogWarning("Refused agent tool {Tool} for {UserId} with key {KeyId}: {Reason}", toolName, userId, keyId, refusal);

                throw new McpException(refusal);
            }

            // Before it runs, so a call that fails is on record too. Never the arguments: they can
            // hold a parent's or child's details.
            logger.LogInformation("Running agent tool {Tool} for {UserId} with key {KeyId}", toolName, userId, keyId);

            return await next(context, cancellationToken);
        };

    private static async Task<string?> GetPersonRefusalAsync(ClaimsPrincipal? user, IServiceProvider? services)
    {
        if (user?.Identity?.IsAuthenticated != true || services is null)
        {
            return "You're not signed in.";
        }

        return await services.GetRequiredService<ITwoFactorPolicyService>().IsSetupRequiredForCurrentUserAsync()
            ? "Your company requires two-factor authentication. Set it up in Lanyard first."
            : null;
    }

    private static async Task<string?> GetToolRefusalAsync(
        McpServerTool tool, ClaimsPrincipal user, IServiceProvider services, Dictionary<CompanyFeature, bool> features)
    {
        if (user.HasClaim(AgentAccess.ReadOnlyClaim, "true") && tool.ProtocolTool.Annotations?.ReadOnlyHint != true)
        {
            return "This connection is read only, so it can't make changes.";
        }

        foreach (RequiresFeatureAttribute required in tool.Metadata.OfType<RequiresFeatureAttribute>())
        {
            CompanyFeature feature = required.Feature;

            if (!features.TryGetValue(feature, out bool enabled))
            {
                enabled = features[feature] = await services.GetRequiredService<ICompanyFeatureService>().IsEnabledForCurrentUserAsync(feature);
            }

            if (!enabled)
            {
                return $"{feature} isn't switched on at this location.";
            }
        }

        return null;
    }
}
