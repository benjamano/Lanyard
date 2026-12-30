using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.Models;
using ModelContextProtocol;

namespace Lanyard.Mcp.Tools;

/// <summary>What the pages' delete questions say about shows, for the tools that delete the same things.</summary>
internal static class ShowCueUse
{
    public static async Task RefuseIfUsedAsync(this IShowCueService showCues, SceneCueKind kind, Guid itemId, bool evenIfUsed)
    {
        IReadOnlyList<string> shows = AgentCaller.Unwrap(await showCues.GetShowsUsingAsync(kind, itemId));

        if (shows.Count > 0 && !evenIfUsed)
        {
            throw new McpException($"Cues in these shows use it: {string.Join(", ", shows)}. Check with the person, then pass evenIfUsed true.");
        }
    }
}
