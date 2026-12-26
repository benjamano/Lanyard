using System.ComponentModel;
using System.Security.Claims;
using Lanyard.Application.Services.Agents;
using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.Enum;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record LocationInfo(int Id, string Name);

public record WhoAmI(string? UserName, List<string> Roles, int? CurrentLocationId, string? CurrentLocation, List<LocationInfo> Locations, bool ReadOnly, string VenueDate, string VenueTime);

[McpServerToolType]
[Authorize]
public class AccountTools(AgentCaller caller, TimeProvider timeProvider)
{
    [McpServerTool(Name = "lanyard_whoami", Title = "Who am I", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The person you are acting as, their roles, the locations you can use, and the venue's date and time.")]
    public async Task<WhoAmI> WhoAmIAsync(ClaimsPrincipal user)
    {
        LocationScope scope = await caller.GetScopeAsync();
        DateTime now = RotaTime.ToVenueLocal(timeProvider.GetUtcNow().UtcDateTime);

        return new WhoAmI(
            user.Identity?.Name,
            [.. user.FindAll(ClaimTypes.Role).Select(x => x.Value).Order()],
            scope.LocationId,
            scope.LocationDisplayName,
            [.. (await caller.GetLocationsAsync()).Select(x => new LocationInfo(x.Id, x.Name))],
            user.HasClaim(AgentAccess.ReadOnlyClaim, "true"),
            now.ToString("yyyy-MM-dd"),
            now.ToString("HH:mm"));
    }
}
