using System.ComponentModel;
using System.Text.Json.Serialization;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record ContractNumber(decimal? Value, string From);

public record ContractInfo(
    string AppliesTo, int? OwnMinShiftsPerWeek, decimal? OwnMinShiftLengthHours, decimal? OwnMinHoursPerWeek, decimal? OwnMaxHoursPerWeek,
    ContractNumber MinShiftsPerWeek, ContractNumber MinShiftLengthHours, ContractNumber MinHoursPerWeek, ContractNumber MaxHoursPerWeek);

public record AllowanceInfo(Guid TypeId, string Type, bool Unlimited, decimal? HoursPerYear, string From);

public record AllowanceChange(
    [property: Description("From lanyard_time_off_types_list.")] Guid TypeId,
    [property: Description("Inherit, Unlimited or Amount")] string Mode,
    [property: Description("Hours a year, with Amount.")] decimal Hours = 0);

public record RotaSettingsInfo(
    int HolidayYearStartMonth, int HolidayYearStartDay, decimal HoursPerDay, bool SendShiftReminders, int ShiftReminderHoursBefore, int ClockInWindowMinutes,
    int MissedClockInAlertMinutes, string PayPeriod, int PayPeriodStartDay, string? PayPeriodAnchorDate, string BreakDeduction, int BreakDeductionMinutes,
    decimal BreakDeductionAfterHours, string YoungWorkerNightWindow);

[JsonConverter(typeof(JsonStringEnumConverter<ContractField>))]
public enum ContractField
{
    [JsonStringEnumMemberName("minShiftsPerWeek")] MinShiftsPerWeek,
    [JsonStringEnumMemberName("minShiftLengthHours")] MinShiftLengthHours,
    [JsonStringEnumMemberName("minHoursPerWeek")] MinHoursPerWeek,
    [JsonStringEnumMemberName("maxHoursPerWeek")] MaxHoursPerWeek
}

// Contracts, time off types and allowances, and the Rota settings page. Contracts and allowances
// are set for the company, a position or a person, and the closest one to the person wins.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
[RequiresFeature(CompanyFeature.StaffScheduling)]
public class StaffTermsTools(
    IContractRequirementService contracts, ITimeOffPolicyService policy, IStaffPositionService positions, IStaffBulkUpdateService bulk,
    ISchedulingSettingsService settings, AgentCaller caller)
{
    private const string PositionHelp = "Give this for a position's. Leave out both ids for the company default.";
    private const string PersonHelp = "Give this for one person's, from lanyard_people_list.";

    [McpServerTool(Name = "lanyard_contracts_get", Title = "Contract limits", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The minimum and maximum shifts and hours for the company, a position or a person: what is set there, and what applies once inherited values are filled in.")]
    public async Task<ContractInfo> GetContractAsync(
        [Description(PositionHelp)] Guid? positionId = null,
        [Description(PersonHelp)] string? userId = null) => await DescribeContractAsync(await CheckTierAsync(positionId, userId), positionId, userId);

    [McpServerTool(Name = "lanyard_contracts_update", Title = "Change contract limits", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Sets the minimum and maximum shifts and hours for the company, a position or a person. Only what you pass is changed.")]
    public async Task<ContractInfo> UpdateContractAsync(
        int? minShiftsPerWeek = null, decimal? minShiftLengthHours = null, decimal? minHoursPerWeek = null, decimal? maxHoursPerWeek = null,
        [Description("Values to remove, so they're inherited again.")] ContractField[]? clear = null,
        [Description(PositionHelp)] Guid? positionId = null,
        [Description(PersonHelp)] string? userId = null)
    {
        int companyId = await CheckTierAsync(positionId, userId);
        ContractRequirement? current = AgentCaller.Unwrap(await contracts.GetTierAsync(companyId, positionId, userId));
        ContractField[] removed = clear ?? [];

        AgentCaller.Unwrap(await contracts.SaveTierAsync(await caller.GetScopeAsync(), new ContractRequirement
        {
            CompanyId = companyId,
            StaffPositionId = positionId,
            UserId = userId,
            MinShiftsPerWeek = removed.Contains(ContractField.MinShiftsPerWeek) ? null : minShiftsPerWeek ?? current?.MinShiftsPerWeek,
            MinShiftLengthHours = removed.Contains(ContractField.MinShiftLengthHours) ? null : minShiftLengthHours ?? current?.MinShiftLengthHours,
            MinHoursPerWeek = removed.Contains(ContractField.MinHoursPerWeek) ? null : minHoursPerWeek ?? current?.MinHoursPerWeek,
            MaxHoursPerWeek = removed.Contains(ContractField.MaxHoursPerWeek) ? null : maxHoursPerWeek ?? current?.MaxHoursPerWeek,
            UpdatedByUserId = await caller.GetUserIdAsync()
        }));

        return await DescribeContractAsync(companyId, positionId, userId);
    }

    [McpServerTool(Name = "lanyard_contracts_update_many", Title = "Change contract limits for several people", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Sets personal contract limits for several people at one location. Only what you pass is changed. Returns how many people changed.")]
    public async Task<int> UpdateContractsAsync(
        string[] userIds,
        int? minShiftsPerWeek = null, decimal? minShiftLengthHours = null, decimal? minHoursPerWeek = null, decimal? maxHoursPerWeek = null,
        [Description("Personal values to remove, so they're inherited again.")] ContractField[]? clear = null,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        ContractField[] removed = clear ?? [];

        BulkFieldChange<T> Change<T>(ContractField field, T? value) where T : struct =>
            removed.Contains(field) ? new BulkFieldChange<T>(BulkFieldMode.Inherit) : value is null ? BulkFieldChange<T>.Keep : new BulkFieldChange<T>(BulkFieldMode.Set, value);

        return AgentCaller.Unwrap(await bulk.ApplyContractAsync(
            await caller.GetScopeAsync(), await caller.GetCompanyIdAsync(), await caller.ResolveLocationAsync(locationId), [.. userIds.Distinct()],
            new BulkContractChange(
                Change(ContractField.MinShiftsPerWeek, minShiftsPerWeek), Change(ContractField.MinShiftLengthHours, minShiftLengthHours),
                Change(ContractField.MinHoursPerWeek, minHoursPerWeek), Change(ContractField.MaxHoursPerWeek, maxHoursPerWeek)),
            await caller.GetUserIdAsync()));
    }

    [McpServerTool(Name = "lanyard_time_off_types_list", Title = "Time off types", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The kinds of time off staff can ask for.")]
    public async Task<List<TimeOffKind>> TypesAsync(bool includeArchived = false) =>
        [.. AgentCaller.Unwrap(await policy.GetTypesAsync(await caller.GetCompanyIdAsync(), includeArchived)).Select(MyTimeOffTools.DescribeType)];

    [McpServerTool(Name = "lanyard_time_off_types_add", Title = "Add a time off type", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds a kind of time off staff can ask for.")]
    public async Task<TimeOffKind> AddTypeAsync(string name, bool paid, [Description("Whether it comes off a yearly allowance.")] bool usesAllowance, string? description = null)
    {
        int companyId = await caller.GetCompanyIdAsync();

        return MyTimeOffTools.DescribeType(AgentCaller.Unwrap(await policy.SaveTypeAsync(await caller.GetScopeAsync(), new TimeOffType
        {
            CompanyId = companyId,
            Name = name,
            Description = ToolFormat.Text(description, null),
            IsPaid = paid,
            DeductsFromAllowance = usesAllowance,
            SortOrder = AgentCaller.Unwrap(await policy.GetTypesAsync(companyId, includeInactive: true)).Count
        })));
    }

    [McpServerTool(Name = "lanyard_time_off_types_update", Title = "Change a time off type", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes a time off type. Only what you pass is changed. Archived types can't be asked for, and requests already made keep them.")]
    public async Task<TimeOffKind> UpdateTypeAsync(
        Guid typeId, string? name = null, bool? paid = null, bool? usesAllowance = null,
        [Description("An empty string removes it.")] string? description = null,
        bool? archived = null)
    {
        CompanyTypes known = await LoadTypesAsync();
        TimeOffType type = known.Find(typeId);
        type.Name = name ?? type.Name;
        type.Description = ToolFormat.Text(description, type.Description);
        type.IsPaid = paid ?? type.IsPaid;
        type.DeductsFromAllowance = usesAllowance ?? type.DeductsFromAllowance;
        bool isArchived = archived ?? !type.IsActive;

        // Archiving is a separate call. Saving always leaves a type in use.
        if (name is not null || paid is not null || usesAllowance is not null || description is not null || (!isArchived && !type.IsActive))
        {
            type.IsActive = true;
            AgentCaller.Unwrap(await policy.SaveTypeAsync(await caller.GetScopeAsync(), type));
        }

        if (isArchived)
        {
            AgentCaller.Unwrap(await policy.DeactivateTypeAsync(await caller.GetScopeAsync(), typeId));
        }

        return MyTimeOffTools.DescribeType((await LoadTypesAsync()).Find(typeId));
    }

    [McpServerTool(Name = "lanyard_time_off_allowances_get", Title = "Time off allowances", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The yearly allowance of each time off type for the company, a position or a person, and whether it's set there or inherited.")]
    public async Task<List<AllowanceInfo>> AllowancesAsync(
        [Description(PositionHelp)] Guid? positionId = null,
        [Description(PersonHelp)] string? userId = null) => await DescribeAllowancesAsync(await CheckTierAsync(positionId, userId), positionId, userId);

    [McpServerTool(Name = "lanyard_time_off_allowances_set", Title = "Set a time off allowance", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Sets the yearly allowance of one time off type for the company, a position or a person.")]
    public async Task<List<AllowanceInfo>> SetAllowanceAsync(
        AllowanceChange change,
        [Description(PositionHelp)] Guid? positionId = null,
        [Description(PersonHelp)] string? userId = null)
    {
        int companyId = await CheckTierAsync(positionId, userId);
        BulkAllowanceMode mode = AgentCaller.ParseEnum<BulkAllowanceMode>(change.Mode, "mode");
        (await LoadTypesAsync()).Find(change.TypeId);

        if (mode == BulkAllowanceMode.Inherit)
        {
            AgentCaller.Unwrap(await policy.RemoveAllowanceAsync(await caller.GetScopeAsync(), companyId, change.TypeId, positionId, userId));
        }
        else
        {
            AgentCaller.Unwrap(await policy.SaveAllowanceAsync(await caller.GetScopeAsync(), new TimeOffAllowance
            {
                CompanyId = companyId,
                TimeOffTypeId = change.TypeId,
                StaffPositionId = positionId,
                UserId = userId,
                IsUnlimited = mode == BulkAllowanceMode.Unlimited,
                AllowanceHours = mode == BulkAllowanceMode.Amount ? change.Hours : 0,
                UpdatedByUserId = await caller.GetUserIdAsync()
            }));
        }

        return await DescribeAllowancesAsync(companyId, positionId, userId);
    }

    [McpServerTool(Name = "lanyard_time_off_allowances_set_many", Title = "Set time off allowances for several people", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Sets personal allowances for several people at one location. Types you leave out aren't changed. Returns how many people changed.")]
    public async Task<int> SetAllowancesAsync(
        string[] userIds, AllowanceChange[] changes, [Description("Leave out for your current location.")] int? locationId = null) =>
        AgentCaller.Unwrap(await bulk.ApplyAllowancesAsync(
            await caller.GetScopeAsync(), await caller.GetCompanyIdAsync(), await caller.ResolveLocationAsync(locationId), [.. userIds.Distinct()],
            [.. changes.Select(x => new BulkAllowanceChange(x.TypeId, AgentCaller.ParseEnum<BulkAllowanceMode>(x.Mode, "mode"), x.Hours))], await caller.GetUserIdAsync()));

    [McpServerTool(Name = "lanyard_rota_settings_get", Title = "Rota settings", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The company's holiday year, pay period, clock-in, reminder and break settings.")]
    public async Task<RotaSettingsInfo> SettingsAsync() => Describe(AgentCaller.Unwrap(await settings.GetSettingsAsync(await caller.GetCompanyIdAsync())));

    [McpServerTool(Name = "lanyard_rota_settings_update", Title = "Change rota settings", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes the company's rota settings, at every location. Only what you pass is changed.")]
    public async Task<RotaSettingsInfo> UpdateSettingsAsync(
        int? holidayYearStartMonth = null, int? holidayYearStartDay = null,
        [Description("Hours a day of time off counts as.")] decimal? hoursPerDay = null,
        bool? sendShiftReminders = null, int? shiftReminderHoursBefore = null,
        [Description("How long before or after a shift starts staff can clock in.")] int? clockInWindowMinutes = null,
        [Description("How late someone is before managers are alerted.")] int? missedClockInAlertMinutes = null,
        [Description("Monthly, Weekly, Fortnightly or FourWeekly")] string? payPeriod = null,
        [Description("Day of the month a monthly pay period starts.")] int? payPeriodStartDay = null,
        [Description("The first day of any one pay period, yyyy-MM-dd. For periods that aren't monthly. An empty string removes it.")] string? payPeriodAnchorDate = null,
        [Description("None, RotaBreak (the break on the rota) or FixedOverThreshold (breakDeductionMinutes off any day over breakDeductionAfterHours)")] string? breakDeduction = null,
        int? breakDeductionMinutes = null, decimal? breakDeductionAfterHours = null,
        [Description("When under-18s can't work: TenToSix or ElevenToSeven")] string? youngWorkerNightWindow = null)
    {
        CompanySchedulingSettings row = AgentCaller.Unwrap(await settings.GetSettingsAsync(await caller.GetCompanyIdAsync()));
        row.FinancialYearStartMonth = holidayYearStartMonth ?? row.FinancialYearStartMonth;
        row.FinancialYearStartDay = holidayYearStartDay ?? row.FinancialYearStartDay;
        row.HoursPerDay = hoursPerDay ?? row.HoursPerDay;
        row.SendShiftReminders = sendShiftReminders ?? row.SendShiftReminders;
        row.ShiftReminderLeadHours = shiftReminderHoursBefore ?? row.ShiftReminderLeadHours;
        row.ClockInWindowMinutes = clockInWindowMinutes ?? row.ClockInWindowMinutes;
        row.MissedClockInAlertMinutes = missedClockInAlertMinutes ?? row.MissedClockInAlertMinutes;
        row.PayPeriod = payPeriod is null ? row.PayPeriod : AgentCaller.ParseEnum<PayPeriodFrequency>(payPeriod, nameof(payPeriod));
        row.PayPeriodStartDay = payPeriodStartDay ?? row.PayPeriodStartDay;
        row.PayPeriodAnchorDate = ToolFormat.OptionalDay(payPeriodAnchorDate, row.PayPeriodAnchorDate, nameof(payPeriodAnchorDate));
        row.BreakDeduction = breakDeduction is null ? row.BreakDeduction : AgentCaller.ParseEnum<BreakDeductionRule>(breakDeduction, nameof(breakDeduction));
        row.BreakDeductionMinutes = breakDeductionMinutes ?? row.BreakDeductionMinutes;
        row.BreakDeductionAfterHours = breakDeductionAfterHours ?? row.BreakDeductionAfterHours;
        row.YoungWorkerNightWindow = youngWorkerNightWindow is null
            ? row.YoungWorkerNightWindow
            : AgentCaller.ParseEnum<YoungWorkerNightWindow>(youngWorkerNightWindow, nameof(youngWorkerNightWindow));

        return Describe(AgentCaller.Unwrap(await settings.SaveSettingsAsync(await caller.GetScopeAsync(), row)));
    }

    private static RotaSettingsInfo Describe(CompanySchedulingSettings x) => new(
        x.FinancialYearStartMonth, x.FinancialYearStartDay, x.HoursPerDay, x.SendShiftReminders, x.ShiftReminderLeadHours, x.ClockInWindowMinutes,
        x.MissedClockInAlertMinutes, x.PayPeriod.ToString(), x.PayPeriodStartDay, ToolFormat.OptionalDate(x.PayPeriodAnchorDate), x.BreakDeduction.ToString(),
        x.BreakDeductionMinutes, x.BreakDeductionAfterHours, x.YoungWorkerNightWindow.ToString());

    // Reading one of these isn't checked by the service, so whose it is gets checked here.
    private async Task<int> CheckTierAsync(Guid? positionId, string? userId)
    {
        int companyId = await caller.GetCompanyIdAsync();

        if (positionId is not null && userId is not null)
        {
            throw new McpException("Give a position or a person, not both.");
        }

        if (userId is not null)
        {
            await caller.RequirePersonAsync(userId);
        }

        if (positionId is not null && AgentCaller.Unwrap(await positions.GetPositionsAsync(companyId)).All(x => x.Id != positionId))
        {
            throw new McpException("There is no such position. Call lanyard_positions_list.");
        }

        return companyId;
    }

    private async Task<ContractInfo> DescribeContractAsync(int companyId, Guid? positionId, string? userId)
    {
        ContractRequirement? own = AgentCaller.Unwrap(await contracts.GetTierAsync(companyId, positionId, userId));
        ResolvedContract applies = AgentCaller.Unwrap(userId is null
            ? await contracts.ResolveAsync(companyId, positionId, null)
            : await contracts.ResolveForUserAsync(userId, companyId));

        return new ContractInfo(
            userId is not null ? "Person" : positionId is not null ? "Position" : "Company",
            own?.MinShiftsPerWeek, own?.MinShiftLengthHours, own?.MinHoursPerWeek, own?.MaxHoursPerWeek,
            new ContractNumber(applies.MinShiftsPerWeek.Value, applies.MinShiftsPerWeek.Source.ToString()),
            new ContractNumber(applies.MinShiftLengthHours.Value, applies.MinShiftLengthHours.Source.ToString()),
            new ContractNumber(applies.MinHoursPerWeek.Value, applies.MinHoursPerWeek.Source.ToString()),
            new ContractNumber(applies.MaxHoursPerWeek.Value, applies.MaxHoursPerWeek.Source.ToString()));
    }

    private async Task<List<AllowanceInfo>> DescribeAllowancesAsync(int companyId, Guid? positionId, string? userId)
    {
        List<TimeOffType> types = AgentCaller.Unwrap(await policy.GetTypesAsync(companyId));
        Dictionary<Guid, ResolvedAllowance> applies = AgentCaller.Unwrap(userId is null
            ? await policy.ResolveAsync(companyId, positionId, null)
            : await policy.ResolveForUserAsync(userId, companyId));

        return [.. types.Where(x => x.DeductsFromAllowance).Select(x =>
        {
            ResolvedAllowance allowance = applies.GetValueOrDefault(x.Id) ?? ResolvedAllowance.None(x.Id);

            return new AllowanceInfo(x.Id, x.Name, allowance.IsUnlimited, allowance is { IsConfigured: true, IsUnlimited: false } ? allowance.Hours : null, allowance.Source.ToString());
        })];
    }

    private async Task<CompanyTypes> LoadTypesAsync() => new(AgentCaller.Unwrap(await policy.GetTypesAsync(await caller.GetCompanyIdAsync(), includeInactive: true)));

    private sealed record CompanyTypes(List<TimeOffType> All)
    {
        public TimeOffType Find(Guid id) => All.FirstOrDefault(x => x.Id == id) ?? throw new McpException("There is no such time off type. Call lanyard_time_off_types_list.");
    }
}
