using System.ComponentModel;
using Lanyard.Application.Services.Home;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DTO.Home;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record MyShift(Guid Id, string Date, string StartTime, string EndTime, int BreakMinutes, string? Position, string? Location, string? Notes, string? OpenRequest);

public record MyShiftList(string From, string To, bool ClockedIn, string? ClockedInSince, List<MyShift> Shifts);

public record Colleague(string Name, string StartTime, string EndTime);

public record HoursEntry(string Date, string ClockIn, string? ClockOut, decimal? Hours, string? Location, bool Approved, bool NeedsReview);

public record MyHours(string From, string To, decimal TotalHours, List<HoursEntry> Entries);

public record OpenShift(MyShift Shift, bool NeedsApproval, string? WhyNot, List<string> MissingTraining);

public record SwapRequest(Guid RequestId, string AskedBy, MyShift Shift, bool YouHaveOffered, List<MyShift> ShiftsYouCouldOffer);

public record SwapOffer(Guid OfferId, string OfferedBy, string Status, MyShift Shift);

public record MyRequest(Guid RequestId, string Kind, string Status, MyShift Shift, List<SwapOffer> Offers);

public record OpenShiftList(List<OpenShift> OpenShifts, List<SwapRequest> SwapRequests, List<MyRequest> YourRequests);

public record RequestAnswer(Guid RequestId, string Kind, string Status);

// My shifts: open to all staff, and only ever about the person the key belongs to.
[McpServerToolType]
[Authorize]
[RequiresFeature(CompanyFeature.StaffScheduling)]
public class MyShiftTools(IRotaService rota, IShiftClaimService claims, ITimeEntryService time, IHomeDayService home, AgentCaller caller, TimeProvider timeProvider)
{
    private const int MaxDays = 92;

    [McpServerTool(Name = "lanyard_my_shifts_list", Title = "My shifts", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Your own published shifts, and whether you're clocked in now. An end time at or before the start is the next day.")]
    public async Task<MyShiftList> ListAsync(
        [Description("yyyy-MM-dd. Leave out for today.")] string? from = null,
        [Description("yyyy-MM-dd, up to 92 days. Leave out for four weeks.")] string? to = null)
    {
        DateOnly first = from is null ? Today : AgentCaller.ParseDate(from, nameof(from));
        (first, DateOnly last) = ToolFormat.Range(first, to is null ? first.AddDays(27) : AgentCaller.ParseDate(to, nameof(to)), MaxDays);
        string userId = await caller.GetUserIdAsync();
        List<Shift> shifts = AgentCaller.Unwrap(await rota.GetShiftsForUserAsync(userId, RotaTime.StartOfDayUtc(first), RotaTime.StartOfDayUtc(last.AddDays(1))));
        List<ShiftClaim> open = AgentCaller.Unwrap(await claims.GetOpenClaimsForUserAsync(userId));
        ClockState clock = AgentCaller.Unwrap(await time.GetClockStateAsync(userId));

        return new MyShiftList(ToolFormat.Date(first), ToolFormat.Date(last), clock.IsClockedIn, ToolFormat.OptionalDateTime(clock.SinceUtc),
            [.. shifts.Select(x => Describe(x, open.FirstOrDefault(c => c.ShiftId == x.Id)?.Kind))]);
    }

    [McpServerTool(Name = "lanyard_my_shifts_colleagues", Title = "Who I'm working with", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Who else is working at the same place during one of your shifts.")]
    public async Task<List<Colleague>> ColleaguesAsync(Guid shiftId)
    {
        List<HomeColleague> people = AgentCaller.Unwrap(await home.GetColleaguesAsync(await caller.GetUserIdAsync(), shiftId));

        return [.. people.Select(x => new Colleague(x.Name, ToolFormat.Time(x.StartUtc), ToolFormat.Time(x.EndUtc)))];
    }

    [McpServerTool(Name = "lanyard_my_hours_list", Title = "My hours", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The hours you've clocked, and whether a manager has approved them. Up to 92 days.")]
    public async Task<MyHours> HoursAsync([Description("yyyy-MM-dd")] string from, [Description("yyyy-MM-dd")] string to)
    {
        (DateOnly first, DateOnly last) = ToolFormat.Range(from, to, MaxDays);
        List<TimeEntry> entries = AgentCaller.Unwrap(await time.GetEntriesForUserAsync(await caller.GetUserIdAsync(), first, last));

        return new MyHours(ToolFormat.Date(first), ToolFormat.Date(last), Math.Round(entries.Sum(x => x.ClockedHours ?? 0m), 2),
            [.. entries.Select(x => new HoursEntry(ToolFormat.Date(x.ClockInUtc), ToolFormat.Time(x.ClockInUtc), ToolFormat.OptionalTime(x.ClockOutUtc),
                x.ClockedHours is decimal hours ? Math.Round(hours, 2) : null, x.Location?.Name, x.IsApproved, x.NeedsReview))]);
    }

    [McpServerTool(Name = "lanyard_open_shifts_list", Title = "Open shifts and swaps", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Open shifts you could ask for, colleagues' swap requests, and your own requests with any offers on them. whyNot says why you can't take a shift.")]
    public async Task<OpenShiftList> OpenAsync()
    {
        ShiftMarketplace market = AgentCaller.Unwrap(await claims.GetMarketplaceAsync(await caller.GetUserIdAsync()));

        return new OpenShiftList(
            [.. market.OpenShifts.Select(x => new OpenShift(Describe(x.Shift, x.MyClaim?.Kind), x.NeedsApproval, x.NotEligibleReason, [.. x.MissingTraining.Select(t => t.CourseName)]))],
            [.. market.SwapRequests.Select(x => new SwapRequest(x.Swap.Id, x.RequesterName, Describe(x.Shift), x.MyOffer is not null, [.. x.ShiftsICanOffer.Select(s => Describe(s))]))],
            [.. market.MyClaims.Select(x => new MyRequest(x.Claim.Id, x.Claim.Kind.ToString(), x.Claim.Status.ToString(), Describe(x.Shift),
                [.. x.Offers.Select(o => new SwapOffer(o.Offer.Id, o.OffererName, o.Offer.Status.ToString(), Describe(o.OfferedShift)))]))]);
    }

    [McpServerTool(Name = "lanyard_open_shifts_pick_up", Title = "Ask for an open shift", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Asks for an open shift for yourself. Approved means it's yours now; Pending means a manager has been told and will decide.")]
    public async Task<RequestAnswer> PickUpAsync(Guid shiftId, [Description("A note for the manager.")] string? note = null) =>
        Describe(AgentCaller.Unwrap(await claims.PickUpAsync(await caller.GetUserIdAsync(), shiftId, note)));

    [McpServerTool(Name = "lanyard_my_shifts_call_off", Title = "Say I can't work a shift", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Tells your managers you can't work one of your shifts. It stays yours until a manager agrees.")]
    public async Task<RequestAnswer> CallOffAsync(Guid shiftId, [Description("Your managers see this.")] string reason) =>
        Describe(AgentCaller.Unwrap(await claims.RequestDropAsync(await caller.GetUserIdAsync(), shiftId, reason)));

    [McpServerTool(Name = "lanyard_my_shifts_ask_swap", Title = "Ask to swap a shift", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Asks your colleagues to swap one of your shifts. They are notified.")]
    public async Task<RequestAnswer> AskSwapAsync(Guid shiftId, [Description("A note your colleagues see.")] string? note = null) =>
        Describe(AgentCaller.Unwrap(await claims.RequestSwapAsync(await caller.GetUserIdAsync(), shiftId, note)));

    [McpServerTool(Name = "lanyard_swaps_offer", Title = "Offer a swap", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Offers one of your shifts in answer to a colleague's swap request. They are notified and choose.")]
    public async Task<RequestAnswer> OfferSwapAsync(Guid swapRequestId, [Description("One of shiftsYouCouldOffer from lanyard_open_shifts_list.")] Guid myShiftId) =>
        Describe(AgentCaller.Unwrap(await claims.OfferSwapAsync(await caller.GetUserIdAsync(), swapRequestId, myShiftId)));

    [McpServerTool(Name = "lanyard_swaps_accept", Title = "Accept a swap offer", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Accepts an offer on your own swap request. Approved means the shifts have swapped; Accepted means it's waiting for a manager.")]
    public async Task<RequestAnswer> AcceptSwapAsync(Guid offerId) =>
        Describe(AgentCaller.Unwrap(await claims.AcceptOfferAsync(await caller.GetUserIdAsync(), offerId)));

    [McpServerTool(Name = "lanyard_my_requests_withdraw", Title = "Withdraw a shift request", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Takes back one of your own open requests or swap offers.")]
    public async Task<bool> WithdrawAsync(Guid requestId) => AgentCaller.Unwrap(await claims.WithdrawAsync(await caller.GetUserIdAsync(), requestId));

    private DateOnly Today => RotaTime.Today(timeProvider.GetUtcNow().UtcDateTime);

    private static RequestAnswer Describe(ShiftClaim x) => new(x.Id, x.Kind.ToString(), x.Status.ToString());

    private static MyShift Describe(Shift x, ShiftClaimKind? openRequest = null) => new(
        x.Id, ToolFormat.Date(x.StartUtc), ToolFormat.Time(x.StartUtc), ToolFormat.Time(x.EndUtc), x.BreakMinutes, x.StaffPosition?.Name, x.Location?.Name, x.Notes, openRequest?.ToString());
}
