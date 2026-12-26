using Lanyard.Application.Services;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using ModelContextProtocol;

namespace Lanyard.Mcp;

// Several of the services behind the kiosk, show and laser tools take any kiosk id. The pages only
// ever hand them one from their company's own list, so every id from an agent is looked up here first.
public class AgentKiosks(IClientService clients)
{
    public async Task<Client> RequireAsync(Guid kioskId) =>
        AgentCaller.Unwrap(await clients.GetClientFromIdAsync(kioskId)) ?? throw new McpException("There is no kiosk with that id.");

    /// <summary>Venue time, to the minute.</summary>
    public static string Local(DateTime utc) => RotaTime.ToVenueLocal(utc).ToString("yyyy-MM-dd HH:mm");

    public static string? Local(DateTime? utc) => utc is DateTime value ? Local(value) : null;
}
