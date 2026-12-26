using System.ComponentModel;
using Lanyard.Application.Services.Home;
using Lanyard.Infrastructure.DTO.Home;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record DayShift(string Name, string Position, string Start, string End, bool ClockedIn);

public record DayGap(Guid ShiftId, string Position, string Start, string End, List<string> AskedBy);

public record DayParty(Guid Id, string Title, string? Room, string Start, string End, int Children, bool PrivateHire, string? Host, [property: Description("Whether any are recorded. Agents can't read what they are: the person has to look in Lanyard.")] bool AllergiesGiven, string? LaserTag);

public record DayChecklist(string Name, string Due, int Done, int Total);

public record DayBoard(string Date, string? Opens, string? Closes, List<DayShift> Shifts, List<DayGap> Gaps, List<DayParty> Parties, int LaserGames, List<DayChecklist> Checklists);

public record DayAtLocation(int LocationId, string Location, bool OpeningHoursSet, DayBoard Today, DayBoard? NextOpenDay);

public record LocationNow(int Id, string Name, string? OpensToday, string? ClosesToday, int WorkingNow, int OpenAlerts);

// The managers' home page. The day board leaves out what the location doesn't have switched on.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
public class HomeTools(IHomeDayService home, AgentCaller caller)
{
    [McpServerTool(Name = "lanyard_today_get", Title = "Today at a location", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Today at a glance: who's working, open shifts, parties and checklists, and the next day it's open.")]
    public async Task<DayAtLocation> TodayAsync([Description("Leave out for your current location.")] int? locationId = null)
    {
        HomeDay x = AgentCaller.Unwrap(await home.GetDayAsync(await caller.GetScopeAsync(), await caller.GetUserIdAsync(), await caller.ResolveLocationAsync(locationId)));

        return new DayAtLocation(x.LocationId, x.LocationName, x.Opening.HoursSet, Describe(x.Today), x.NextOpenDay is null ? null : Describe(x.NextOpenDay));
    }

    [McpServerTool(Name = "lanyard_today_locations", Title = "Locations today", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Each location with how many people are working now and how many alerts are open. With only one location the counts are left at 0.")]
    [Authorize(Roles = "Admin")]
    public async Task<List<LocationNow>> LocationsAsync() =>
        [.. AgentCaller.Unwrap(await home.GetLocationsAsync(await caller.GetScopeAsync())).Select(x => new LocationNow(
            x.Id, x.Name, ToolFormat.OptionalTime(x.Opening.OpensUtc), ToolFormat.OptionalTime(x.Opening.ClosesUtc), x.WorkingNow, x.OpenAlerts))];

    private static DayBoard Describe(HomeBoard x) => new(
        ToolFormat.Date(x.Date), ToolFormat.OptionalTime(x.OpensUtc), ToolFormat.OptionalTime(x.ClosesUtc),
        [.. x.Shifts.Select(s => new DayShift(s.Name, s.Position, ToolFormat.Time(s.StartUtc), ToolFormat.Time(s.EndUtc), s.HasClockedIn))],
        [.. x.Gaps.Select(g => new DayGap(g.ShiftId, g.Position, ToolFormat.Time(g.StartUtc), ToolFormat.Time(g.EndUtc), [.. g.AskedBy]))],
        [.. x.Parties.Select(p => new DayParty(
            p.Id, p.Title, p.Room, ToolFormat.Time(p.StartUtc), ToolFormat.Time(p.EndUtc), p.Children, p.IsPrivateHire, p.HostName, p.Allergies is not null, ToolFormat.OptionalTime(p.LaserTagUtc)))],
        x.Games.Count,
        [.. x.Checklists.Select(c => new DayChecklist(c.Name, ToolFormat.Time(c.DueUtc), c.Done, c.Total))]);
}
