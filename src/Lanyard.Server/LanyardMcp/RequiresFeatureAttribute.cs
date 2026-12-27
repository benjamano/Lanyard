using Lanyard.Infrastructure.Enum;

namespace Lanyard.Mcp;

// The feature a tool belongs to. AgentToolRules hides and refuses the tool where it's switched off,
// as RouteAuthorizationGate does for the feature's pages.
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequiresFeatureAttribute(CompanyFeature feature) : Attribute
{
    public CompanyFeature Feature { get; } = feature;
}
