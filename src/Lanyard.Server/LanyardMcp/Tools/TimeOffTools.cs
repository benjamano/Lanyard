using System.ComponentModel;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record TimeOffKind(Guid Id, string Name, string? Description, bool Paid, bool UsesAllowance, bool Archived);

public record TimeOffAllowanceLeft(string Type, bool Unlimited, decimal? AllowanceHours, decimal ApprovedHours, decimal PendingHours, decimal? RemainingHours);

public record TimeOffInfo(Guid Id, string Type, string From, string To, decimal Hours, string Status, string? Notes, string? DecisionReason);

public record MyTimeOff(string HolidayYear, decimal HoursPerDay, List<TimeOffAllowanceLeft> Balances, List<TimeOffKind> Types, List<TimeOffInfo> Requests);

public record TimeOffCost(decimal Hours, decimal HoursPerDay, decimal? RemainingHours, List<string> Warnings);

public record TimeOffSaved(TimeOffInfo Request, List<string> Warnings);

public record StaffTimeOff(TimeOffInfo Request, string UserId, string Name, decimal? RemainingHours, List<string> Warnings, List<string> OthersOff);

public record StaffTimeOffList(int LocationId, List<StaffTimeOff> Requests);

// Time off on My shifts: open to all staff, about the person themselves.
[McpServerToolType]
[Authorize]
[RequiresFeature(CompanyFeature.StaffScheduling)]
public class MyTimeOffTools(ITimeOffService timeOff, ITimeOffPolicyService policy, AgentCaller caller, TimeProvider timeProvider)
{
    [McpServerTool(Name = "lanyard_my_time_off_list", Title = "My time off", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Your time off requests from the last 90 days onwards, what allowance you have left this holiday year, and the types you can ask for.")]
    public async Task<MyTimeOff> ListAsync([Description("A day in the holiday year to work balances out for, yyyy-MM-dd. Leave out for today.")] string? balancesOn = null)
    {
        string userId = await caller.GetUserIdAsync();
        int companyId = await caller.GetCompanyIdAsync();
        DateOnly today = RotaTime.Today(timeProvider.GetUtcNow().UtcDateTime);
        TimeOffBalances balances = AgentCaller.Unwrap(await timeOff.GetBalancesAsync(userId, companyId, balancesOn is null ? today : AgentCaller.ParseDate(balancesOn, nameof(balancesOn))));

        return new MyTimeOff(balances.Year.Label, balances.HoursPerDay, [.. balances.Balances.Select(DescribeBalance)],
            [.. AgentCaller.Unwrap(await policy.GetTypesAsync(companyId)).Select(DescribeType)],
            [.. AgentCaller.Unwrap(await timeOff.GetRequestsForUserAsync(userId, today.AddDays(-90))).Select(Describe)]);
    }

    [McpServerTool(Name = "lanyard_my_time_off_preview", Title = "Check a time off request", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("What a time off request would use and any warnings. Nothing is sent.")]
    public async Task<TimeOffCost> PreviewAsync(
        [Description("From lanyard_my_time_off_list.")] Guid typeId,
        [Description("First day off, yyyy-MM-dd.")] string from,
        [Description("Last day off, yyyy-MM-dd.")] string to,
        [Description("Leave out for full days.")] decimal? hours = null) =>
        DescribeCost(await DraftAsync(timeOff, caller, await caller.GetUserIdAsync(), typeId, from, to, hours, null, forManager: false));

    [McpServerTool(Name = "lanyard_my_time_off_request", Title = "Ask for time off", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Asks for time off for yourself. Your managers are told and decide.")]
    public async Task<TimeOffSaved> RequestAsync(
        [Description("From lanyard_my_time_off_list.")] Guid typeId,
        [Description("First day off, yyyy-MM-dd.")] string from,
        [Description("Last day off, yyyy-MM-dd.")] string to,
        [Description("Leave out for full days.")] decimal? hours = null,
        [Description("Your managers see this.")] string? notes = null)
    {
        int location = (await caller.GetScopeAsync()).LocationId ?? throw new McpException("Your key isn't for a location, so time off can't be sent to a manager.");
        string userId = await caller.GetUserIdAsync();
        (TimeOffRequestDraft draft, _) = await DraftAsync(timeOff, caller, userId, typeId, from, to, hours, notes, forManager: false);

        return DescribeSaved(AgentCaller.Unwrap(await timeOff.SubmitAsync(userId, location, draft)));
    }

    [McpServerTool(Name = "lanyard_my_time_off_cancel", Title = "Cancel my time off", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Cancels one of your own requests. Approved time off can be cancelled until the day it starts.")]
    public async Task<bool> CancelAsync(Guid requestId) => AgentCaller.Unwrap(await timeOff.CancelAsync(await caller.GetUserIdAsync(), requestId));

    // Full days unless the hours are given, worked out the way the request dialog does it.
    internal static async Task<(TimeOffRequestDraft Draft, TimeOffPreview Preview)> DraftAsync(
        ITimeOffService service, AgentCaller caller, string userId, Guid typeId, string from, string to, decimal? hours, string? notes, bool forManager)
    {
        DateOnly first = AgentCaller.ParseDate(from, nameof(from));
        DateOnly last = AgentCaller.ParseDate(to, nameof(to));
        int companyId = await caller.GetCompanyIdAsync();
        decimal perDay = AgentCaller.Unwrap(await service.GetBalancesAsync(userId, companyId, first)).HoursPerDay;
        TimeOffRequestDraft draft = new(typeId, first, last, hours ?? (last.DayNumber - first.DayNumber + 1) * perDay, notes);

        return (draft, AgentCaller.Unwrap(await service.PreviewAsync(userId, companyId, draft, forManager)));
    }

    internal static TimeOffCost DescribeCost((TimeOffRequestDraft Draft, TimeOffPreview Preview) x) =>
        new(x.Draft.Hours, x.Preview.HoursPerDay, x.Preview.Balance?.RemainingHours, x.Preview.Warnings);

    internal static TimeOffSaved DescribeSaved(TimeOffSubmitResult x) => new(Describe(x.Request), x.Warnings);

    internal static TimeOffKind DescribeType(TimeOffType x) => new(x.Id, x.Name, x.Description, x.IsPaid, x.DeductsFromAllowance, !x.IsActive);

    internal static TimeOffInfo Describe(TimeOffRequest x) => new(
        x.Id, x.TimeOffType?.Name ?? "Time off", ToolFormat.Date(x.StartDate), ToolFormat.Date(x.EndDate), x.Hours, x.Status.ToString(), x.Notes, x.DecisionReason);

    internal static TimeOffAllowanceLeft DescribeBalance(TimeOffBalance x) =>
        new(x.Type.Name, x.Allowance.IsUnlimited, x.Allowance.IsUnlimited ? null : x.Allowance.Hours, x.ApprovedHours, x.PendingHours, x.RemainingHours);
}

// The Time off page.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
[RequiresFeature(CompanyFeature.StaffScheduling)]
public class TimeOffTools(ITimeOffService timeOff, ICompanyLocationService locations, AgentCaller caller, TimeProvider timeProvider)
{
    [McpServerTool(Name = "lanyard_time_off_list", Title = "Staff time off", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Staff time off requests, with what allowance each person has left and who else is off.")]
    public async Task<StaffTimeOffList> ListAsync(
        [Description("Pending, Upcoming or Recent")] string show = "Pending",
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);
        List<TimeOffRequestView> requests = AgentCaller.Unwrap(await timeOff.GetRequestsForLocationAsync(
            await caller.GetScopeAsync(), location, AgentCaller.ParseEnum<TimeOffListFilter>(show, nameof(show))));

        return new StaffTimeOffList(location,
            [.. requests.Select(x => new StaffTimeOff(MyTimeOffTools.Describe(x.Request), x.Request.UserId, x.DisplayName, x.Balance?.RemainingHours, x.Warnings, x.OthersOff))]);
    }

    [McpServerTool(Name = "lanyard_time_off_balances", Title = "Someone's time off balance", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("What time off someone has used and has left in a holiday year.")]
    public async Task<List<TimeOffAllowanceLeft>> BalancesAsync(
        [Description("From lanyard_people_list.")] string userId,
        [Description("Any day in the holiday year, yyyy-MM-dd. Leave out for today.")] string? on = null)
    {
        await caller.RequirePersonAsync(userId);
        DateOnly day = on is null ? RotaTime.Today(timeProvider.GetUtcNow().UtcDateTime) : AgentCaller.ParseDate(on, nameof(on));

        return [.. AgentCaller.Unwrap(await timeOff.GetBalancesAsync(userId, await caller.GetCompanyIdAsync(), day)).Balances.Select(MyTimeOffTools.DescribeBalance)];
    }

    [McpServerTool(Name = "lanyard_time_off_decide", Title = "Decide a time off request", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Approves or rejects time off. Rejecting an approved request withdraws it, or ends it from tomorrow if it has started. The person is told straight away.")]
    public async Task<TimeOffInfo> DecideAsync(Guid requestId, bool approve, [Description("Needed to reject. The person sees it.")] string? reason = null)
    {
        TimeOffRequest decided = AgentCaller.Unwrap(await timeOff.DecideAsync(await caller.GetScopeAsync(), requestId, approve, reason, await caller.GetUserIdAsync()));

        return MyTimeOffTools.Describe(decided);
    }

    [McpServerTool(Name = "lanyard_time_off_record", Title = "Record time off for someone", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Records time off for a member of staff, for example when they call in sick. It is approved straight away and can be in the past. It doesn't take them off any shifts.")]
    public async Task<TimeOffSaved> RecordAsync(
        [Description("Someone at that location, from lanyard_people_list.")] string userId,
        [Description("From lanyard_time_off_types_list.")] Guid typeId,
        [Description("First day off, yyyy-MM-dd.")] string from,
        [Description("Last day off, yyyy-MM-dd.")] string to,
        [Description("Leave out for full days.")] decimal? hours = null,
        string? notes = null,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);
        Result<List<UserProfile>> people = await locations.GetUsersInLocationAsync(location);

        if (AgentCaller.Unwrap(people).All(x => x.Id != userId))
        {
            throw new McpException("That person doesn't work at this location.");
        }

        (TimeOffRequestDraft draft, _) = await MyTimeOffTools.DraftAsync(timeOff, caller, userId, typeId, from, to, hours, notes, forManager: true);

        return MyTimeOffTools.DescribeSaved(AgentCaller.Unwrap(await timeOff.RecordForUserAsync(await caller.GetScopeAsync(), userId, location, draft, await caller.GetUserIdAsync())));
    }
}
