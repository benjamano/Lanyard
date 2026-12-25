using System.ComponentModel;
using Lanyard.Application.Services;
using Lanyard.Infrastructure.DTO;
using Lanyard.Shared.Projection.Shows;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record PlayingShow(
    Guid KioskId, string KioskName, int Display, Guid ShowId, string ShowName, int Scene, int SceneCount, string? SceneName, int? NextScene, bool Paused,
    [property: Description("Played on request, so the screen goes back to its usual show afterwards.")] bool OnRequest);

public record ShowKiosk(Guid Id, string Name, bool Connected, bool HasScreens);

public record PlayingShows(List<PlayingShow> Playing, List<ShowKiosk> Kiosks);

// Play on screen, and the live controls: Admin and Manager.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
public class ShowPlaybackTools(IProjectionProgramService programs, IProjectionProgramRunnerService runner, IClientService clients, AgentKiosks kiosks)
{
    [McpServerTool(Name = "lanyard_shows_playing", Title = "What's on the screens", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The shows playing on your kiosks' screens now, and the kiosks you can play one on. Scenes and displays count from 0.")]
    public async Task<PlayingShows> PlayingAsync()
    {
        List<ClientConnectedWithCapabilitiesDTO> all = [.. AgentCaller.Unwrap(await clients.GetClientsWithCapabilitiesAsync()).OrderBy(x => x.Name)];

        // The runner holds every company's screens.
        Dictionary<Guid, string> mine = all.ToDictionary(x => x.Id, x => x.Name);

        return new PlayingShows(
            [.. runner.GetRunningStates().Where(x => mine.ContainsKey(x.ClientId)).OrderBy(x => mine[x.ClientId]).ThenBy(x => x.DisplayIndex).Select(x => Describe(x, mine[x.ClientId]))],
            [.. all.Select(x => new ShowKiosk(x.Id, x.Name, x.IsCurrentlyConnected, x.ProjectionEnabled))]);
    }

    [McpServerTool(Name = "lanyard_shows_play", Title = "Play a show on a screen", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Plays a show on a screen in the venue now, over what it normally shows. Afterwards the screen goes back to its usual show. The kiosk must be connected.")]
    public async Task<PlayRequest> PlayAsync(
        Guid showId,
        Guid kioskId,
        [Description("The display, from 0.")] int display = 0,
        [Description("Once, LoopUntilStopped, or AsScreenIsSetUp.")] string repeat = nameof(ShowTriggerRepeat.Once),
        [Description("Play the unpublished draft, to try it out.")] bool draft = false)
    {
        string kiosk = (await kiosks.RequireAsync(kioskId)).Name;
        string show = AgentCaller.Unwrap(await programs.GetProjectionProgramAsync(showId)) is { IsActive: true } found
            ? found.Name
            : throw new McpException("There is no show with that id. See lanyard_shows_list.");

        if (display < 0)
        {
            throw new McpException("display counts from 0.");
        }

        if (!AgentCaller.Unwrap(await clients.IsClientConnectedAsync(kioskId)))
        {
            throw new McpException("That kiosk isn't connected.");
        }

        AgentCaller.Unwrap(await programs.TriggerProjectionProgramAsync(
            showId, kioskId, display, AgentCaller.ParseEnum<ShowTriggerRepeat>(repeat, nameof(repeat)), ShowTriggerPriority.Normal, draft));

        return new PlayRequest(kioskId, display, $"Asked {kiosk} to play {show}. Check lanyard_shows_playing in a few seconds.");
    }

    [McpServerTool(Name = "lanyard_shows_control", Title = "Control a playing show", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Pauses, resumes, skips or stops the show on a screen in the venue. Stopping a show played on request brings the screen's usual one back.")]
    public async Task<PlayRequest> ControlAsync(
        Guid kioskId,
        [Description("Pause, Resume, Next, Previous, GoTo or Stop.")] string action,
        [Description("The display, from 0.")] int display = 0,
        [Description("For GoTo: the scene, from 0.")] int? scene = null)
    {
        // The runner takes any kiosk's id.
        await kiosks.RequireAsync(kioskId);
        ShowAction wanted = AgentCaller.ParseEnum<ShowAction>(action, nameof(action));

        Result<bool> result = wanted switch
        {
            ShowAction.Pause => runner.Pause(kioskId, display),
            ShowAction.Resume => runner.Resume(kioskId, display),
            ShowAction.Next => runner.SkipToNextStep(kioskId, display),
            ShowAction.Previous => runner.SkipToPreviousStep(kioskId, display),
            ShowAction.GoTo => runner.SkipToStep(kioskId, display, scene ?? throw new McpException("Say which scene to go to.")),
            _ => runner.Stop(kioskId, display)
        };

        // Stopping only ends the run; without this the screen keeps its last picture.
        if (wanted == ShowAction.Stop)
        {
            await clients.CloseTemporaryProjectionWindowOnClientAsync(kioskId, display);
        }

        AgentCaller.Unwrap(result);

        return new PlayRequest(kioskId, display, "Done.");
    }

    private static PlayingShow Describe(ProjectionRunState x, string kioskName) => new(
        x.ClientId, kioskName, x.DisplayIndex, x.ProgramId, x.ProgramName, x.CurrentStepIndex, x.Scenes.Count, x.CurrentScene?.Name, x.NextStepIndex, x.IsPaused, x.IsTemporaryTrigger);
}

public record PlayRequest(Guid KioskId, int Display, string Message);

public enum ShowAction { Pause, Resume, Next, Previous, GoTo, Stop }
