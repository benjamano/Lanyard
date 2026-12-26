using System.ComponentModel;
using Lanyard.Application.Services.AudioClips;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record ClipScheduleInfo(
    Guid ScheduleId, string Name, bool On, Guid ClipId, string? Clip, bool ClipDeleted, int LocationId, string? Location, string Plays, string When, string? Time, int? Minutes, List<string> Days,
    List<string> NextPlays, bool LocationHasOpeningHours);

public record ClipScheduleList(List<ClipScheduleInfo> Schedules);

// Clip schedules are on the Audio clips page, where only an Admin, or a Manager at their own location,
// can add or change one.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
[RequiresFeature(CompanyFeature.AudioClips)]
public class AudioClipScheduleTools(IAudioClipScheduleService schedules, AgentCaller caller)
{
    [McpServerTool(Name = "lanyard_clip_schedules_list", Title = "List clip schedules", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("When clips play by themselves on a location's kiosks, with the next few times. One set by opening or closing time doesn't play where the location has no opening hours. One whose clip was deleted never plays.")]
    public async Task<ClipScheduleList> ListAsync() =>
        new([.. AgentCaller.Unwrap(await schedules.ListAsync(await caller.GetScopeAsync())).Select(Describe)]);

    [McpServerTool(Name = "lanyard_clip_schedules_save", Title = "Add or change a clip schedule", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds a schedule that plays a clip out loud on all of a location's kiosks, or changes one if scheduleId is given. When changing, only what you pass is changed. "
        + "A new schedule is on straight away.")]
    public async Task<ClipScheduleInfo> SaveAsync(
        [Description("The schedule to change. Leave out to add one.")] Guid? scheduleId = null,
        [Description("Needed when adding.")] string? name = null,
        [Description("From lanyard_clips_list. Needed when adding.")] Guid? clipId = null,
        [Description("AtTime, BeforeClosing or AfterOpening. Needed when adding.")] string? when = null,
        [Description("HH:mm, for AtTime.")] string? time = null,
        [Description("0 to 240, for BeforeClosing and AfterOpening.")] int? minutes = null,
        [Description("Day names such as Monday. Every day if left out when adding.")] string[]? days = null,
        [Description("When adding, leave out for your current location.")] int? locationId = null)
    {
        AudioClipSchedule? current = scheduleId is Guid id ? (await LoadAsync(id)).Schedule : null;

        if (current is null && (name is null || clipId is null || when is null))
        {
            throw new McpException("To add a schedule, give name, clipId and when.");
        }

        AudioClipScheduleAnchor anchor = when is null ? current!.Anchor : AgentCaller.ParseEnum<AudioClipScheduleAnchor>(when, nameof(when));

        if (anchor == AudioClipScheduleAnchor.AtTime ? minutes is not null : time is not null)
        {
            throw new McpException("time is for AtTime, and minutes is for BeforeClosing and AfterOpening.");
        }

        if (anchor != AudioClipScheduleAnchor.AtTime && minutes is null && (current is null || current.Anchor == AudioClipScheduleAnchor.AtTime))
        {
            throw new McpException($"Give minutes, from 0 to {AudioClipSchedule.MaxOffsetMinutes}.");
        }

        AudioClipSchedule schedule = new()
        {
            Id = current?.Id ?? Guid.Empty,
            Name = name ?? current!.Name,
            AudioClipId = clipId ?? current!.AudioClipId,
            LocationId = current is not null && locationId is null ? current.LocationId : await caller.ResolveLocationAsync(locationId),
            Anchor = anchor,
            TimeOfDay = time is null ? current?.TimeOfDay : AgentCaller.ParseTime(time, nameof(time)),
            OffsetMinutes = minutes ?? current?.OffsetMinutes ?? 0,
            DaysOfWeek = days is not null ? Weekdays.Parse(days) : current?.DaysOfWeek ?? Weekdays.EveryDay
        };

        AudioClipSchedule saved = AgentCaller.Unwrap(await schedules.SaveAsync(await caller.GetScopeAsync(), schedule, await caller.GetUserIdAsync()));

        return Describe(await LoadAsync(saved.Id));
    }

    [McpServerTool(Name = "lanyard_clip_schedules_set_enabled", Title = "Turn a clip schedule on or off", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Turns a clip schedule on or off without deleting it. While it's on, its clip plays out loud in the venue at its times.")]
    public async Task<ClipScheduleInfo> SetEnabledAsync(Guid scheduleId, bool enabled)
    {
        AgentCaller.Unwrap(await schedules.SetEnabledAsync(await caller.GetScopeAsync(), scheduleId, enabled));

        return Describe(await LoadAsync(scheduleId));
    }

    [McpServerTool(Name = "lanyard_clip_schedules_remove", Title = "Delete a clip schedule", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Deletes a clip schedule. This can't be undone. The clip itself stays.")]
    public async Task<ClipScheduleList> RemoveAsync(Guid scheduleId)
    {
        AgentCaller.Unwrap(await schedules.DeleteAsync(await caller.GetScopeAsync(), scheduleId));

        return await ListAsync();
    }

    private async Task<AudioClipScheduleSummary> LoadAsync(Guid scheduleId) =>
        AgentCaller.Unwrap(await schedules.ListAsync(await caller.GetScopeAsync())).FirstOrDefault(x => x.Schedule.Id == scheduleId)
        ?? throw new McpException("There's no such schedule. Call lanyard_clip_schedules_list to see them.");

    private static ClipScheduleInfo Describe(AudioClipScheduleSummary summary)
    {
        AudioClipSchedule x = summary.Schedule;
        bool clipDeleted = x.AudioClip?.DeleteDate is not null;
        bool atTime = x.Anchor == AudioClipScheduleAnchor.AtTime;

        return new ClipScheduleInfo(
            x.Id, x.Name, x.IsEnabled, x.AudioClipId, x.AudioClip?.Name, clipDeleted, x.LocationId, x.Location?.Name, AudioClipScheduleRules.Describe(x), x.Anchor.ToString(),
            atTime ? x.TimeOfDay?.ToString("HH:mm") : null, atTime ? null : x.OffsetMinutes, Weekdays.Names(x.DaysOfWeek),
            x.IsEnabled && !clipDeleted ? [.. summary.NextPlaysLocal.Select(t => t.ToString("yyyy-MM-dd HH:mm"))] : [], summary.LocationHasHours);
    }
}
