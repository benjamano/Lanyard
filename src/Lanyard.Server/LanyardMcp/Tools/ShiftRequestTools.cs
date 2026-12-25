using System.ComponentModel;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record RequestedShift(Guid Id, string Date, string StartTime, string EndTime, string? Position);

public record StaffShiftRequest(Guid RequestId, string Kind, string Person, RequestedShift Shift, string? SwapWith, RequestedShift? SwapShift, string? Note, string AskedAt, string? Problem);

public record ShiftRequestList(int LocationId, bool PickUpsAndSwapsNeedApproval, List<StaffShiftRequest> Requests);

// The Shift requests page.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
[RequiresFeature(CompanyFeature.StaffScheduling)]
public class ShiftRequestTools(IShiftClaimService claims, AgentCaller caller)
{
    [McpServerTool(Name = "lanyard_shift_requests_list", Title = "Shift requests", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Requests waiting for a manager: picking up an open shift (Pickup), not being able to work one (Drop), and agreed swaps (Swap). "
        + "Several people can ask for the same open shift; approve one of them. problem says why approving would be refused.")]
    public async Task<ShiftRequestList> ListAsync([Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);
        ShiftClaimReview review = AgentCaller.Unwrap(await claims.GetReviewAsync(await caller.GetScopeAsync(), location, await caller.GetUserIdAsync()));
        LocationSchedulingSettings settings = AgentCaller.Unwrap(await claims.GetLocationSettingsAsync(location));

        return new ShiftRequestList(location, settings.ClaimsNeedApproval, [.. review.Pickups.SelectMany(x => x.Claims).Concat(review.Drops).Concat(review.Swaps).Select(Describe)]);
    }

    [McpServerTool(Name = "lanyard_shift_requests_decide", Title = "Decide a shift request", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Approves or turns down a shift request. The people involved are told straight away, and an approval changes the rota.")]
    public async Task<bool> DecideAsync(Guid requestId, bool approve, [Description("The person sees this.")] string? reason = null) =>
        AgentCaller.Unwrap(await claims.DecideAsync(await caller.GetScopeAsync(), requestId, approve, reason, await caller.GetUserIdAsync()));

    [McpServerTool(Name = "lanyard_shift_requests_set_approval", Title = "Set whether pick-ups and swaps need approval", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Whether picking up open shifts and swapping need a manager's approval at a location, or go ahead on their own.")]
    public async Task<bool> SetApprovalAsync(bool needApproval, [Description("Leave out for your current location.")] int? locationId = null) =>
        AgentCaller.Unwrap(await claims.SaveLocationSettingsAsync(
            await caller.GetScopeAsync(), await caller.ResolveLocationAsync(locationId), needApproval, await caller.GetUserIdAsync())).ClaimsNeedApproval;

    private static StaffShiftRequest Describe(ClaimReviewItem x) => new(
        x.Claim.Id, x.Claim.Kind.ToString(), x.PersonName, Describe(x.Shift), x.OtherPersonName, x.OtherShift is null ? null : Describe(x.OtherShift),
        x.Claim.Note, ToolFormat.OptionalDateTime(x.Claim.RequestedUtc)!, x.Problem);

    private static RequestedShift Describe(Shift x) => new(x.Id, ToolFormat.Date(x.StartUtc), ToolFormat.Time(x.StartUtc), ToolFormat.Time(x.EndUtc), x.StaffPosition?.Name);
}
