using System.ComponentModel;
using Lanyard.Application.Services.ClientReleases;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Enum;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record KioskRelease(string Version, string PublishedAt, bool Stable, int PcsRunningIt, string? PromotedAt, string? WithdrawnAt, string? WithdrawnReason);

public record KioskReleases(string? CurrentStable, string? CurrentCanary, List<KioskRelease> Releases);

// The Kiosk releases page. A release goes to every company's kiosks, so PlatformAdmin only.
[McpServerToolType]
[Authorize(Roles = LanyardRoles.PlatformAdmin)]
public class ClientReleaseTools(IClientReleaseAdminService releases)
{
    [McpServerTool(Name = "lanyard_releases_list", Title = "List kiosk releases", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Every kiosk software release, newest first, with how many PCs across all companies run it.")]
    public async Task<KioskReleases> ListAsync(CancellationToken cancellationToken) => await LoadAsync(refresh: false, cancellationToken);

    [McpServerTool(Name = "lanyard_releases_refresh", Title = "Check for new kiosk releases", Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Checks GitHub for new kiosk releases now, then lists them. The list checks by itself every few minutes.")]
    public async Task<KioskReleases> RefreshAsync(CancellationToken cancellationToken) => await LoadAsync(refresh: true, cancellationToken);

    private async Task<KioskReleases> LoadAsync(bool refresh, CancellationToken cancellationToken)
    {
        IReadOnlyList<ClientReleaseOverviewDTO> all = AgentCaller.Unwrap(await releases.GetOverviewAsync(refresh, cancellationToken));
        List<ClientRelease> known = [.. all.Select(x => x.Release)];

        return new KioskReleases(
            ClientTargetVersionResolver.Resolve(ClientUpdateRing.Stable, null, known).TargetVersion,
            ClientTargetVersionResolver.Resolve(ClientUpdateRing.Canary, null, known).TargetVersion,
            [.. all.Select(x => new KioskRelease(x.Release.Version, AgentKiosks.Local(x.Release.PublishedAt), x.IsStable, x.ReportedPcCount,
                AgentKiosks.Local(x.Release.PromotedToStableAt), AgentKiosks.Local(x.Release.WithdrawnAt), x.Release.WithdrawnReason))]);
    }

    [McpServerTool(Name = "lanyard_releases_promote", Title = "Make a kiosk release stable", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Makes a release the stable one. Every company's Stable kiosks move to it the next time they restart.")]
    public async Task<KioskReleases> PromoteAsync(string version, CancellationToken cancellationToken)
    {
        AgentCaller.Unwrap(await releases.PromoteAsync(version, cancellationToken));

        return await ListAsync(cancellationToken);
    }

    [McpServerTool(Name = "lanyard_releases_set_withdrawn", Title = "Withdraw or restore a kiosk release", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Withdraws a bad release, or restores a withdrawn one. Every company's kiosks on a withdrawn release move back to an earlier one the next time they restart.")]
    public async Task<KioskReleases> SetWithdrawnAsync(
        string version,
        [Description("true to withdraw, false to restore")] bool withdrawn,
        [Description("Needed to withdraw. Shown on the Kiosk releases page.")] string? reason = null,
        CancellationToken cancellationToken = default)
    {
        AgentCaller.Unwrap(withdrawn
            ? await releases.WithdrawAsync(version, reason ?? string.Empty, cancellationToken)
            : await releases.RestoreAsync(version, cancellationToken));

        return await ListAsync(cancellationToken);
    }
}
