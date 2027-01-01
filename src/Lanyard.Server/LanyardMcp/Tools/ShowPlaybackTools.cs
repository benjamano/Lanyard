using System.ComponentModel;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.DTO;
using Lanyard.Shared.Projection.Shows;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record PlayingShow(
    Guid KioskId, string KioskName, int Display, Guid ShowId, string ShowName, int Scene, int SceneCount, string? SceneName, int? NextScene, bool Paused,
    [property: Description("Played on request, so the screen goes back to its usual show afterwards.")] bool OnRequest,
    [property: Description("Lights, clips or music its scenes should have set off that didn't happen.")] string[]? CueProblems = null);

public record ShowDisplay(int Display, string Name);

public record ShowKiosk(Guid Id, string Name, bool Connected, List<ShowDisplay> Displays);

public record PlayingShows(List<PlayingShow> Playing, List<ShowKiosk> Kiosks);

// Play on screen, and the live controls: Admin and Manager.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
public class ShowPlaybackTools(IProjectionProgramService programs, IShowService shows, IProjectionProgramRunnerService runner, IClientService clients, ISceneCueService cues, AgentKiosks kiosks)
{
    [McpServerTool(Name = "lanyard_shows_playing", Title = "What's on the screens", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The shows playing on your kiosks' screens now, and the kiosks you can play one on. Scenes and displays count from 0.")]
    public async Task<PlayingShows> PlayingAsync()
    {
        List<ClientConnectedWithCapabilitiesDTO> all = [.. AgentCaller.Unwrap(await clients.GetClientsWithCapabilitiesAsync()).OrderBy(x => x.Name)];

        // The runner holds every company's screens.
        Dictionary<Guid, string> mine = all.ToDictionary(x => x.Id, x => x.Name);

        List<ShowKiosk> available = [];

        foreach (ClientConnectedWithCapabilitiesDTO x in all)
        {
            available.Add(new ShowKiosk(x.Id, x.Name, x.IsCurrentlyConnected, await DisplaysAsync(x.Id)));
        }

        return new PlayingShows(
            [.. runner.GetRunningStates().Where(x => mine.ContainsKey(x.ClientId)).OrderBy(x => mine[x.ClientId]).ThenBy(x => x.DisplayIndex).Select(x => Describe(x, mine[x.ClientId]))],
            available);
    }

    [McpServerTool(Name = "lanyard_shows_play", Title = "Play a show on a screen", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Plays a show on a screen in the venue now, over what it normally shows. Afterwards the screen goes back to its usual show. The kiosk must be connected, and the show published unless you play the draft.")]
    public async Task<PlayRequest> PlayAsync(
        Guid showId,
        Guid kioskId,
        [Description("The display, from 0.")] int display = 0,
        [Description("Once, LoopUntilStopped, or AsScreenIsSetUp.")] string repeat = nameof(ShowTriggerRepeat.Once),
        [Description("Play the unpublished draft, to try it out.")] bool draft = false,
        [Description("Set off its scenes' lights, clips and music too. Left out: yes, except for a draft.")] bool? withCues = null)
    {
        string kiosk = (await kiosks.RequireAsync(kioskId)).Name;
        ShowDetails show = AgentCaller.Unwrap(await shows.GetShowAsync(showId));

        if (show.Published is null && !draft)
        {
            throw new McpException("That show has never been published. Publish it, or pass draft true to try it out.");
        }

        await RequireDisplayAsync(kioskId, display);

        if (!AgentCaller.Unwrap(await clients.IsClientConnectedAsync(kioskId)))
        {
            throw new McpException("That kiosk isn't connected.");
        }

        AgentCaller.Unwrap(await programs.TriggerProjectionProgramAsync(
            showId, kioskId, display, AgentCaller.ParseEnum<ShowTriggerRepeat>(repeat, nameof(repeat)), ShowTriggerPriority.Normal, draft, withCues));

        return new PlayRequest(kioskId, display, $"Asked {kiosk} to play {show.Show.Name}. Check lanyard_shows_playing in a few seconds.");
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

        // A display can be unplugged while its show is still running.
        if (!runner.GetRunningStates().Any(x => x.ClientId == kioskId && x.DisplayIndex == display))
        {
            await RequireDisplayAsync(kioskId, display);
        }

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
            AgentCaller.Unwrap(await clients.CloseTemporaryProjectionWindowOnClientAsync(kioskId, display));
        }

        AgentCaller.Unwrap(result);

        return new PlayRequest(kioskId, display, "Done.");
    }

    private async Task<List<ShowDisplay>> DisplaysAsync(Guid kioskId) =>
        [.. AgentCaller.Unwrap(await clients.GetClientAvailableScreensAsync(kioskId)).Select(x => new ShowDisplay(x.Index, x.Name))];

    // A kiosk uses its first screen for a display it doesn't have.
    private async Task RequireDisplayAsync(Guid kioskId, int display)
    {
        if (!(await DisplaysAsync(kioskId)).Any(x => x.Display == display))
        {
            throw new McpException("That kiosk has no such display. See lanyard_shows_playing; they count from 0.");
        }
    }

    private PlayingShow Describe(ProjectionRunState x, string kioskName) => new(
        x.ClientId, kioskName, x.DisplayIndex, x.ProgramId, x.ProgramName, x.CurrentStepIndex, x.Scenes.Count, x.CurrentScene?.Name, x.NextStepIndex, x.IsPaused, x.IsTemporaryTrigger,
        cues.GetProblems(x.ClientId, x.DisplayIndex) is { Count: > 0 } problems ? [.. problems.Select(p => p.Text)] : null);
}

public record PlayRequest(Guid KioskId, int Display, string Message);

public enum ShowAction { Pause, Resume, Next, Previous, GoTo, Stop }
