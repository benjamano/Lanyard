using System.ComponentModel;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record ConnectedScreen(int Display, string Name, int Width, int Height);

public record ScreenTime(
    [property: Description("The show to play. It must be published.")] Guid ShowId,
    [property: Description("Monday to Sunday, or Every, Weekdays or Weekends.")] string[] Days,
    [property: Description("HH:mm")] string Start,
    [property: Description("HH:mm. Before the start means it runs past midnight; the same as the start means all day.")] string End);

public record ScreenSetUp(
    Guid ScreenId, int Display, Guid ShowId, string? ShowName, bool RepeatForever, int Repeats, int? Width, int? Height,
    bool FullScreen, bool Borderless, bool DarkTheme, IReadOnlyList<ScreenTime> Schedule);

public record KioskScreens(Guid KioskId, List<ConnectedScreen> Connected, List<ScreenSetUp> SetUp);

public record RemovedItem(Guid Id, string Message);

// The Screens section of a kiosk's settings: Admin only.
[McpServerToolType]
[Authorize(Roles = "Admin")]
public class KioskScreenTools(IClientService clients, IChannelScheduleService channels, IShowService shows, AgentKiosks kiosks)
{
    [McpServerTool(Name = "lanyard_kiosk_screens_list", Title = "List a kiosk's screens", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The screens plugged into a kiosk, and the show and schedule set up on each.")]
    public async Task<KioskScreens> ListAsync(Guid kioskId)
    {
        await kiosks.RequireAsync(kioskId);

        return new KioskScreens(kioskId,
            [.. AgentCaller.Unwrap(await clients.GetClientAvailableScreensAsync(kioskId)).OrderBy(x => x.Index).Select(x => new ConnectedScreen(x.Index, x.Name, x.Width, x.Height))],
            [.. AgentCaller.Unwrap(await clients.GetClientProjectionSettingsAsync(kioskId)).OrderBy(x => x.DisplayIndex).Select(x => Describe(x, x.ScheduleSlots))]);
    }

    [McpServerTool(Name = "lanyard_kiosk_screens_add", Title = "Put a show on a screen", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Sets the show a kiosk's screen always plays. It starts on the screen in the venue as soon as the kiosk is connected, but only once it's published. "
        + "To play something once, use lanyard_shows_play. To change a screen's show, remove what's set up and add it again.")]
    public async Task<ScreenSetUp> AddAsync(
        Guid kioskId,
        [Description("The display number from lanyard_kiosk_screens_list, starting at 0.")] int display,
        Guid showId,
        bool repeatForever = true,
        [Description("Times to repeat it when not repeating forever.")] int repeats = 0,
        [Description("Leave out for the screen's own size.")] int? width = null,
        int? height = null,
        bool fullScreen = true,
        bool borderless = true,
        bool darkTheme = false)
    {
        await kiosks.RequireAsync(kioskId);

        ClientAvailableScreen screen = AgentCaller.Unwrap(await clients.GetClientAvailableScreensAsync(kioskId)).FirstOrDefault(x => x.Index == display)
            ?? throw new McpException("The kiosk has no screen with that display number. See lanyard_kiosk_screens_list.");

        if (AgentCaller.Unwrap(await clients.GetClientProjectionSettingsAsync(kioskId)).Any(x => x.DisplayIndex == display))
        {
            throw new McpException("That screen already has a show set up. Remove it first, or give it a schedule.");
        }

        // The saving below takes any show id.
        await RequireShowAsync(showId);

        if (repeats < 0)
        {
            throw new McpException("repeats can't be less than 0.");
        }

        Guid id = AgentCaller.Unwrap(await clients.AddClientProjectionAsync(new ClientProjectionSettings
        {
            ClientId = kioskId,
            DisplayIndex = display,
            ProjectionProgramId = showId,
            RepeatInfinitely = repeatForever,
            RepeatNumberOfTimes = repeats,
            Width = width ?? screen.Width,
            Height = height ?? screen.Height,
            IsFullScreen = fullScreen,
            IsBorderless = borderless,
            IsDarkTheme = darkTheme
        }));

        return await LoadAsync(id);
    }

    [McpServerTool(Name = "lanyard_kiosk_screens_remove", Title = "Take a show off a screen", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Removes what's set up on a screen, and its schedule. The screen in the venue stops playing it. This can't be undone.")]
    public async Task<RemovedItem> RemoveAsync([Description("screenId from lanyard_kiosk_screens_list.")] Guid screenId)
    {
        await LoadAsync(screenId);
        AgentCaller.Unwrap(await clients.DeleteClientProjectionSettingsAsync(screenId));

        return new RemovedItem(screenId, "Removed.");
    }

    [McpServerTool(Name = "lanyard_kiosk_screens_set_schedule", Title = "Schedule a screen", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Replaces a screen's whole schedule. The first time that covers the moment wins; outside them all it plays its usual show. "
        + "An empty list clears it. The screen in the venue switches over at its next scene.")]
    public async Task<ScreenSetUp> SetScheduleAsync([Description("screenId from lanyard_kiosk_screens_list.")] Guid screenId, ScreenTime[] times)
    {
        await LoadAsync(screenId);

        AgentCaller.Unwrap(await channels.SaveSlotsAsync(screenId, [.. times.Select(x => new ClientProjectionScheduleSlot
        {
            ProjectionProgramId = x.ShowId,
            Days = (int)(x.Days ?? []).Aggregate(ShowDays.None, (days, day) => days | AgentCaller.ParseEnum<ShowDays>(day, "days")),
            StartTime = AgentCaller.ParseTime(x.Start, "start"),
            EndTime = AgentCaller.ParseTime(x.End, "end")
        })]));

        return await LoadAsync(screenId);
    }

    private async Task RequireShowAsync(Guid showId)
    {
        if (!AgentCaller.Unwrap(await shows.GetShowSummariesAsync()).Any(x => x.Id == showId))
        {
            throw new McpException("There is no show with that id. See lanyard_shows_list.");
        }
    }

    private async Task<ScreenSetUp> LoadAsync(Guid screenId)
    {
        DisplayChannel channel = AgentCaller.Unwrap(await channels.GetChannelAsync(screenId));

        return Describe(channel.Settings, channel.Slots);
    }

    private static ScreenSetUp Describe(ClientProjectionSettings x, IEnumerable<ClientProjectionScheduleSlot> slots) => new(
        x.Id, x.DisplayIndex, x.ProjectionProgramId, x.ProjectionProgram?.Name, x.RepeatInfinitely, x.RepeatNumberOfTimes, x.Width, x.Height,
        x.IsFullScreen, x.IsBorderless, x.IsDarkTheme,
        [.. slots.OrderBy(s => s.SortOrder).Select(s => new ScreenTime(s.ProjectionProgramId, DayNames((ShowDays)s.Days), s.StartTime.ToString("HH:mm"), s.EndTime.ToString("HH:mm")))]);

    private static string[] DayNames(ShowDays days) =>
        [.. Enum.GetValues<DayOfWeek>().Where(x => days.HasFlag(ShowChannel.DayFlag(x))).Select(x => x.ToString())];
}
