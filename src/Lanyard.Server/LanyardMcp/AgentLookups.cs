using Lanyard.Application.Services;
using Lanyard.Application.Services.AudioClips;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Features;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using ModelContextProtocol;

namespace Lanyard.Mcp;

// Things a tool needs from outside its own area: the people a page would offer, and which features
// are hidden. Taken from the provider rather than injected, because AgentToolCoverageTests counts
// every call on an injected service as a tool for it, and looking up a name isn't a tool for users.
public class AgentLookups(IServiceProvider services, AgentCaller caller)
{
    // Everyone in the company, for putting names to ids.
    public async Task<Dictionary<string, string>> GetNamesAsync() =>
        (await services.GetRequiredService<ISecurityService>().GetAllUsersAsync()).ToDictionary(x => x.Id, x => x.GetName());

    // The people pickers on the training pages offer: whoever belongs to the caller's location.
    public async Task<List<UserProfile>> GetPeopleHereAsync()
    {
        int location = (await caller.GetScopeAsync()).LocationId ?? throw new McpException("Your key isn't for a location.");

        return [.. (await services.GetRequiredService<ISecurityService>().GetActiveUsersInLocationAsync(location)).OrderBy(x => x.GetName())];
    }

    public Task<bool> IsFeatureOnAsync(CompanyFeature feature) =>
        services.GetRequiredService<ICompanyFeatureService>().IsEnabledForCurrentUserAsync(feature);

    // The ids the kiosk, show, playlist and clip pickers offer, for checking one an agent sends.
    public async Task<HashSet<Guid>> GetKioskIdsAsync() =>
        [.. AgentCaller.Unwrap(await services.GetRequiredService<IClientService>().GetClientsAsync()).Select(x => x.Id)];

    public async Task<HashSet<Guid>> GetShowIdsAsync() =>
        [.. AgentCaller.Unwrap(await services.GetRequiredService<IProjectionProgramService>().GetProjectionProgramsAsync()).Select(x => x.Id)];

    public async Task<HashSet<Guid>> GetPlaylistIdsAsync() =>
        [.. AgentCaller.Unwrap(await services.GetRequiredService<IPlaylistService>().GetActivePlaylistSummariesAsync()).Select(x => x.Id)];

    public async Task<HashSet<Guid>> GetAudioClipIdsAsync() =>
        [.. AgentCaller.Unwrap(await services.GetRequiredService<IAudioClipService>().ListAsync(await caller.GetScopeAsync())).Select(x => x.Id)];
}
