using System.ComponentModel;
using System.Text.Json.Serialization;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record AvailabilityWindow(Guid Id, string Day, bool AllDay, string? StartTime, string? EndTime, string Kind, string? From, string? Until, string? Notes);

public record AvailabilityInfo(string UserId, bool? UnderEighteen, int? MaxShiftsPerWeek, decimal? MaxHoursPerWeek, List<AvailabilityWindow> Windows);

// Availability on My shifts, and on the user editor for the people a manager looks after. The
// service lets staff through only to their own.
[McpServerToolType]
[Authorize]
[RequiresFeature(CompanyFeature.StaffScheduling)]
public class AvailabilityTools(IStaffAvailabilityService availability, IYoungWorkerService youngWorkers, AgentCaller caller, TimeProvider timeProvider)
{
    private const string WhoseHelp = "Leave out for yourself. Managers can give a user id.";

    [McpServerTool(Name = "lanyard_availability_get", Title = "Availability", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The times someone can't work or prefers to work each week, and how much they'd like to work.")]
    public async Task<AvailabilityInfo> GetAsync([Description(WhoseHelp)] string? userId = null) => await DescribeAsync(await WhoAsync(userId));

    [McpServerTool(Name = "lanyard_availability_save", Title = "Add or change availability", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds a weekly time someone can't work or prefers to work, or changes one if you give windowId. Only what you pass is changed. Leave out both times when adding for all day.")]
    public async Task<AvailabilityInfo> SaveAsync(
        [Description("Leave out to add one.")] Guid? windowId = null,
        [Description("For example Monday. Needed when adding.")] string? day = null,
        [Description("Unavailable or Preferred. Unavailable when adding, if left out.")] string? kind = null,
        [Description("HH:mm")] string? startTime = null,
        [Description("HH:mm. Before the start means the next day.")] string? endTime = null,
        [Description("true makes it all day.")] bool allDay = false,
        [Description("First day it applies, yyyy-MM-dd. An empty string removes it.")] string? from = null,
        [Description("Last day it applies, yyyy-MM-dd. An empty string removes it.")] string? until = null,
        [Description("An empty string removes the notes.")] string? notes = null,
        [Description(WhoseHelp)] string? userId = null)
    {
        string who = await WhoAsync(userId);
        string actingUserId = await caller.GetUserIdAsync();
        StaffAvailability row;

        if (windowId is Guid id)
        {
            row = AgentCaller.Unwrap(await availability.GetAsync(await caller.GetScopeAsync(), who, actingUserId)).FirstOrDefault(x => x.Id == id)
                ?? throw new McpException("There is no such time. Call lanyard_availability_get.");
        }
        else
        {
            // All day until times are given. The service sets the company.
            row = new StaffAvailability
            {
                CompanyId = 0,
                UserId = who,
                DayOfWeek = AgentCaller.ParseEnum<DayOfWeek>(day ?? string.Empty, nameof(day)),
                Kind = AvailabilityKind.Unavailable
            };
        }

        if (!allDay && (startTime is not null || endTime is not null) && row.IsAllDay && (startTime is null || endTime is null))
        {
            throw new McpException("Give both a start and an end time, or neither for all day.");
        }

        row.DayOfWeek = day is null ? row.DayOfWeek : AgentCaller.ParseEnum<DayOfWeek>(day, nameof(day));
        row.Kind = kind is null ? row.Kind : AgentCaller.ParseEnum<AvailabilityKind>(kind, nameof(kind));
        row.StartTime = allDay ? TimeOnly.MinValue : startTime is null ? row.StartTime : AgentCaller.ParseTime(startTime, nameof(startTime));
        row.EndTime = allDay ? TimeOnly.MinValue : endTime is null ? row.EndTime : AgentCaller.ParseTime(endTime, nameof(endTime));

        // The same start and end is how all day is stored, so it can't be let through by accident.
        if (!allDay && (startTime is not null || endTime is not null) && row.StartTime == row.EndTime)
        {
            throw new McpException("Give different start and end times, or allDay.");
        }

        row.EffectiveFrom = ToolFormat.OptionalDay(from, row.EffectiveFrom, nameof(from));
        row.EffectiveTo = ToolFormat.OptionalDay(until, row.EffectiveTo, nameof(until));
        row.Notes = ToolFormat.Text(notes, row.Notes);
        AgentCaller.Unwrap(await availability.SaveAsync(await caller.GetScopeAsync(), row, actingUserId));

        return await DescribeAsync(who);
    }

    [McpServerTool(Name = "lanyard_availability_remove", Title = "Remove availability", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Removes one of the weekly times from lanyard_availability_get.")]
    public async Task<bool> RemoveAsync(Guid windowId, [Description(WhoseHelp)] string? userId = null)
    {
        string who = await WhoAsync(userId);
        string actingUserId = await caller.GetUserIdAsync();

        // Must be on that person's list, so an id alone doesn't reach anyone else's.
        if (AgentCaller.Unwrap(await availability.GetAsync(await caller.GetScopeAsync(), who, actingUserId)).All(x => x.Id != windowId))
        {
            throw new McpException("There is no such time. Call lanyard_availability_get.");
        }

        return AgentCaller.Unwrap(await availability.RemoveAsync(await caller.GetScopeAsync(), windowId, actingUserId));
    }

    [McpServerTool(Name = "lanyard_availability_set_preference", Title = "Set how much someone wants to work", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The most someone would like to work each week. Only what you pass is changed. It's a preference, not their contract.")]
    public async Task<AvailabilityInfo> SetPreferenceAsync(
        [Description("1 to 14")] int? maxShiftsPerWeek = null,
        [Description("Up to 100")] decimal? maxHoursPerWeek = null,
        [Description("Values to remove.")] WorkPreference[]? clear = null,
        [Description(WhoseHelp)] string? userId = null)
    {
        string who = await WhoAsync(userId);
        string actingUserId = await caller.GetUserIdAsync();
        StaffWorkPreference? current = AgentCaller.Unwrap(await availability.GetPreferenceAsync(await caller.GetScopeAsync(), who, actingUserId));
        WorkPreference[] removed = clear ?? [];

        AgentCaller.Unwrap(await availability.SavePreferenceAsync(await caller.GetScopeAsync(), who,
            removed.Contains(WorkPreference.MaxShiftsPerWeek) ? null : maxShiftsPerWeek ?? current?.MaxShiftsPerWeek,
            removed.Contains(WorkPreference.MaxHoursPerWeek) ? null : maxHoursPerWeek ?? current?.MaxHoursPerWeek, actingUserId));

        return await DescribeAsync(who);
    }

    private async Task<string> WhoAsync(string? userId)
    {
        string self = await caller.GetUserIdAsync();

        if (string.IsNullOrWhiteSpace(userId) || userId == self)
        {
            return self;
        }

        await caller.RequirePersonAsync(userId);

        return userId;
    }

    private async Task<AvailabilityInfo> DescribeAsync(string userId)
    {
        string self = await caller.GetUserIdAsync();
        List<StaffAvailability> windows = AgentCaller.Unwrap(await availability.GetAsync(await caller.GetScopeAsync(), userId, self));
        StaffWorkPreference? preference = AgentCaller.Unwrap(await availability.GetPreferenceAsync(await caller.GetScopeAsync(), userId, self));

        // Staff are only told that the young worker limits apply to them.
        bool? underEighteen = userId == self
            ? AgentCaller.Unwrap(await youngWorkers.IsYoungWorkerAsync(self, await caller.GetCompanyIdAsync(), RotaTime.Today(timeProvider.GetUtcNow().UtcDateTime)))
            : null;

        return new AvailabilityInfo(userId, underEighteen, preference?.MaxShiftsPerWeek, preference?.MaxHoursPerWeek,
            [.. windows.Select(x => new AvailabilityWindow(x.Id, x.DayOfWeek.ToString(), x.IsAllDay, x.IsAllDay ? null : ToolFormat.Time(x.StartTime), x.IsAllDay ? null : ToolFormat.Time(x.EndTime),
                x.Kind.ToString(), ToolFormat.OptionalDate(x.EffectiveFrom), ToolFormat.OptionalDate(x.EffectiveTo), x.Notes))]);
    }
}

[JsonConverter(typeof(JsonStringEnumConverter<WorkPreference>))]
public enum WorkPreference
{
    [JsonStringEnumMemberName("maxShiftsPerWeek")] MaxShiftsPerWeek,
    [JsonStringEnumMemberName("maxHoursPerWeek")] MaxHoursPerWeek
}
