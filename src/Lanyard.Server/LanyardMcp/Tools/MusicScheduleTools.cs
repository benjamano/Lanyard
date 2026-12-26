using System.ComponentModel;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.MusicScheduling;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record MusicSchedulePartInfo(
    Guid PartId, string Name, List<string> Days, string StartTime, string EndTime, bool EndsNextDay, bool MusicOff, Guid? PlaylistId, string? Playlist, bool PlaylistIsEmpty, int? Volume);

public record MusicScheduleKioskInfo(Guid KioskId, string Name);

public record MusicScheduleInfo(int LocationId, bool On, List<MusicSchedulePartInfo> Parts, List<MusicScheduleKioskInfo> Kiosks, List<string> AutomationRulesThatAlsoChangeTheMusic);

// The same roles as the Music schedule page. The service checks the location and the playlist.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
public class MusicScheduleTools(IMusicScheduleService schedules, AgentCaller caller)
{
    [McpServerTool(Name = "lanyard_music_schedule_get", Title = "Get the music schedule", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("A location's weekly music schedule: which playlist plays, and how loud, at each part of the day, and the kiosks that follow it. "
        + "Times with nothing scheduled leave the music as it is.")]
    public async Task<MusicScheduleInfo> GetAsync([Description("Leave out for your current location.")] int? locationId = null) =>
        await DescribeAsync(await caller.ResolveLocationAsync(locationId));

    [McpServerTool(Name = "lanyard_music_schedule_set_enabled", Title = "Turn the music schedule on or off", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Turns a location's music schedule on or off. Once on, the location's kiosks follow it by themselves, so music can start playing out loud within a minute.")]
    public async Task<MusicScheduleInfo> SetEnabledAsync(bool enabled, [Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);
        AgentCaller.Unwrap(await schedules.SetEnabledAsync(await caller.GetScopeAsync(), location, enabled, await caller.GetUserIdAsync()));

        return await DescribeAsync(location);
    }

    [McpServerTool(Name = "lanyard_music_schedule_save_part", Title = "Add or change a part of the day", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds a part of the day to a location's music schedule, or changes one if partId is given. When changing, only what you pass is changed. "
        + "Parts can't overlap. If the schedule is on, a change to the part running now can change what's playing out loud.")]
    public async Task<MusicScheduleInfo> SavePartAsync(
        [Description("The part to change. Leave out to add one.")] Guid? partId = null,
        [Description("For example Before opening. Needed when adding.")] string? name = null,
        [Description("HH:mm. Needed when adding.")] string? startTime = null,
        [Description("HH:mm. Needed when adding. Earlier than the start means it ends the next day.")] string? endTime = null,
        [Description("Day names such as Monday: the days it starts on. Every day if left out when adding.")] string[]? days = null,
        [Description("The playlist to play. See lanyard_playlists_list.")] Guid? playlistId = null,
        [Description("true for no music: the kiosks pause.")] bool musicOff = false,
        [Description("0 to 100")] int? volume = null,
        [Description("true to leave the kiosks at whatever volume they are at.")] bool keepVolume = false,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);

        if (musicOff && (playlistId is not null || volume is not null))
        {
            throw new McpException("musicOff can't go with a playlist or a volume.");
        }

        if (keepVolume && volume is not null)
        {
            throw new McpException("Give volume or keepVolume, not both.");
        }

        MusicDaypart part;

        if (partId is Guid id)
        {
            MusicDaypart current = (await LoadAsync(location)).Dayparts.FirstOrDefault(x => x.Id == id)
                ?? throw new McpException("There's no such part of the day at this location. Call lanyard_music_schedule_get to see them.");

            part = new MusicDaypart
            {
                Id = id,
                Name = name ?? current.Name,
                DaysOfWeek = days is null ? current.DaysOfWeek : Weekdays.Parse(days),
                StartTime = startTime is null ? current.StartTime : AgentCaller.ParseTime(startTime, nameof(startTime)),
                EndTime = endTime is null ? current.EndTime : AgentCaller.ParseTime(endTime, nameof(endTime)),
                PlaylistId = musicOff ? null : playlistId ?? current.PlaylistId,
                Volume = keepVolume ? null : volume ?? current.Volume
            };
        }
        else
        {
            if (name is null || startTime is null || endTime is null || (playlistId is null && !musicOff))
            {
                throw new McpException("To add a part of the day, give name, startTime, endTime, and either playlistId or musicOff.");
            }

            part = new MusicDaypart
            {
                Name = name,
                DaysOfWeek = days is null ? Weekdays.EveryDay : Weekdays.Parse(days),
                StartTime = AgentCaller.ParseTime(startTime, nameof(startTime)),
                EndTime = AgentCaller.ParseTime(endTime, nameof(endTime)),
                PlaylistId = playlistId,
                Volume = volume
            };
        }

        // As the page's dialog: with the music off there's no volume to set.
        if (part.PlaylistId is null)
        {
            if (volume is not null)
            {
                throw new McpException("The music is off for this part of the day, so there's no volume to set. Give a playlistId too.");
            }

            part.Volume = null;
        }

        AgentCaller.Unwrap(await schedules.SaveDaypartAsync(await caller.GetScopeAsync(), location, part, await caller.GetUserIdAsync()));

        return await DescribeAsync(location);
    }

    [McpServerTool(Name = "lanyard_music_schedule_remove_part", Title = "Delete a part of the day", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Deletes a part of the day from a location's music schedule. Its times then leave the music as it is.")]
    public async Task<MusicScheduleInfo> RemovePartAsync(Guid partId, [Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);
        AgentCaller.Unwrap(await schedules.DeleteDaypartAsync(await caller.GetScopeAsync(), location, partId, await caller.GetUserIdAsync()));

        return await DescribeAsync(location);
    }

    private async Task<MusicSchedule> LoadAsync(int locationId) => AgentCaller.Unwrap(await schedules.GetScheduleAsync(await caller.GetScopeAsync(), locationId));

    private async Task<MusicScheduleInfo> DescribeAsync(int locationId)
    {
        LocationScope scope = await caller.GetScopeAsync();
        MusicSchedule schedule = await LoadAsync(locationId);
        Dictionary<Guid, int> songCounts = AgentCaller.Unwrap(await schedules.GetPlaylistSongCountsAsync());

        return new MusicScheduleInfo(
            locationId,
            schedule.IsEnabled,
            [.. schedule.Dayparts.OrderBy(x => x.StartTime).ThenBy(x => x.Name).Select(x => new MusicSchedulePartInfo(
                x.Id, x.Name, Weekdays.Names(x.DaysOfWeek), x.StartTime.ToString("HH:mm"), x.EndTime.ToString("HH:mm"), x.EndsNextDay, x.PlaylistId is null,
                x.PlaylistId, x.Playlist?.Name, x.PlaylistId is Guid playlist && songCounts.GetValueOrDefault(playlist) == 0, x.Volume))],
            [.. AgentCaller.Unwrap(await schedules.GetLocationKiosksAsync(scope, locationId)).Select(x => new MusicScheduleKioskInfo(x.ClientId, x.Name))],
            AgentCaller.Unwrap(await schedules.GetConflictingAutomationRulesAsync(scope, locationId)));
    }
}
