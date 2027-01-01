using System.ComponentModel;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Dmx;
using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Dmx;
using Lanyard.Infrastructure.Models;
using Lanyard.Infrastructure.Models.Dmx;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record LightingKiosk(Guid Id, string Name, bool Connected, bool HasDmx);

public record ChannelLevel(
    [property: Description("DMX channel, 1 to 512.")] int Channel,
    [property: Description("0 to 255. 255 is full.")] int Value);

public record SceneSummary(Guid Id, string Name, bool Running, bool Loop, bool Momentary, bool FollowsMusic, int Steps, IReadOnlyList<string> Keys);

public record LightingDesk(
    Guid KioskId, bool Blackout, [property: Description("0 to 255. Scales every light.")] int GrandMaster,
    [property: Description("Channels that are above 0.")] List<ChannelLevel> Levels, List<SceneSummary> Scenes);

public record SceneStep(Guid Id, int Number, string Name, double Seconds, double Beats, double FadeSeconds, List<ChannelLevel> Levels);

public record SceneInfo(Guid Id, Guid KioskId, string Name, bool Running, bool Loop, bool Momentary, bool FollowsMusic, IReadOnlyList<string> Keys, List<SceneStep> Steps, IReadOnlyList<string> UsedByAutomations);

// The DMX desk and scene editor. The desk's Live/Blind switch and its lock belong to one open page,
// so they can't be seen from here: lanyard_lighting_set_levels is what Live does, and editing scenes
// is always Blind, as in the editor.
[McpServerToolType]
[Authorize(Roles = "Admin, CanManageDmxSystems")]
public class LightingTools(IDmxDeskService desk, IDmxSceneService scenes, IDmxFixtureService fixtures, IClientService clients, IShowCueService showCues, AgentKiosks kiosks)
{
    private const int MaxHoldSeconds = 60;

    // The scene editor won't take these as shortcuts either: they move between boxes and buttons.
    private static readonly string[] KeysNotAllowed = ["tab", "enter", "escape", "shift", "control", "alt", "meta"];

    [McpServerTool(Name = "lanyard_lighting_kiosks", Title = "Kiosks with lights", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The kiosks in your company, and which of them have lights connected.")]
    public async Task<List<LightingKiosk>> KiosksAsync() =>
        [.. AgentCaller.Unwrap(await clients.GetClientsWithCapabilitiesAsync()).OrderByDescending(x => x.DmxEnabled).ThenBy(x => x.Name)
            .Select(x => new LightingKiosk(x.Id, x.Name, x.IsCurrentlyConnected, x.DmxEnabled))];

    [McpServerTool(Name = "lanyard_lighting_get", Title = "See the lights", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("What a kiosk's lights are doing now, and its scenes. The fixtures are in lanyard_lighting_fixtures.")]
    public async Task<LightingDesk> GetAsync(Guid kioskId)
    {
        await kiosks.RequireAsync(kioskId);

        DmxOutputState output = AgentCaller.Unwrap(await desk.GetOutputStateAsync(kioskId));
        HashSet<Guid> running = [.. AgentCaller.Unwrap(await desk.GetRunningSceneIdsAsync(kioskId))];

        return new LightingDesk(kioskId, output.IsBlackout, output.GrandMaster,
            Levels(AgentCaller.Unwrap(await desk.GetChannelsAsync(kioskId)).Where(x => x.Value > 0)),
            [.. AgentCaller.Unwrap(await scenes.GetScenesForClientAsync(kioskId)).OrderBy(x => x.Name).Select(x => new SceneSummary(
                x.Id, x.Name, running.Contains(x.Id), x.Loop, x.IsMomentary, x.BpmSyncEnabled, x.StepCount, x.KeyBindings))]);
    }

    [McpServerTool(Name = "lanyard_lighting_set_levels", Title = "Set light levels", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes the lights in the venue straight away, like moving faders with the desk Live. Channels you leave out stay as they are. "
        + "A running scene or a blackout can still override them. See lanyard_lighting_fixtures for which channel does what.")]
    public async Task<LightingDesk> SetLevelsAsync(Guid kioskId, ChannelLevel[] levels)
    {
        await kiosks.RequireAsync(kioskId);

        if (levels.Length == 0)
        {
            throw new McpException("Say which channels to set.");
        }

        AgentCaller.Unwrap(await desk.SetChannelsAsync(kioskId, Channels(levels)));

        return await GetAsync(kioskId);
    }

    [McpServerTool(Name = "lanyard_lighting_set_output", Title = "Blackout and grand master", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Turns every light on a kiosk off with a blackout, brings them back, or sets the overall brightness. It happens in the venue straight away.")]
    public async Task<LightingDesk> SetOutputAsync(Guid kioskId, bool? blackout = null, [Description("0 to 255. 255 is full.")] int? grandMaster = null)
    {
        await kiosks.RequireAsync(kioskId);

        if (blackout is null && grandMaster is null)
        {
            throw new McpException("Pass blackout, grandMaster or both.");
        }

        byte? level = grandMaster is int wanted ? Level(wanted, nameof(grandMaster)) : null;

        if (level is byte master)
        {
            AgentCaller.Unwrap(await desk.SetGrandMasterAsync(kioskId, master));
        }

        if (blackout is bool dark)
        {
            AgentCaller.Unwrap(await desk.SetBlackoutAsync(kioskId, dark));
        }

        return await GetAsync(kioskId);
    }

    [McpServerTool(Name = "lanyard_lighting_play_scene", Title = "Play a lighting scene", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Starts a scene on the lights in the venue. A momentary scene, which plays while its button is held down, needs holdSeconds.")]
    public async Task<LightingDesk> PlaySceneAsync(Guid sceneId, [Description("Stop it after this long. 0.1 to 60 for a momentary scene.")] double? holdSeconds = null)
    {
        DmxSceneDTO scene = AgentCaller.Unwrap(await scenes.GetSceneByIdAsync(sceneId));

        if (holdSeconds is double hold && !(hold is >= 0.1 and <= 86400))
        {
            throw new McpException("holdSeconds must be at least 0.1, and no more than a day.");
        }

        // Nobody is holding a button, so without a limit it would never be let go.
        if (scene.IsMomentary && holdSeconds is null or > MaxHoldSeconds)
        {
            throw new McpException($"This scene is momentary. Pass holdSeconds, up to {MaxHoldSeconds}.");
        }

        AgentCaller.Unwrap(await desk.StartSceneAsync(scene.ClientId, sceneId, holdSeconds is double seconds ? TimeSpan.FromSeconds(seconds) : null));

        return await GetAsync(scene.ClientId);
    }

    [McpServerTool(Name = "lanyard_lighting_stop_scenes", Title = "Stop lighting scenes", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Stops one scene, or every scene on a kiosk. The lights stay as they are at that moment, except after a momentary scene, which puts them back to what is underneath.")]
    public async Task<LightingDesk> StopScenesAsync(Guid kioskId, [Description("Leave out to stop them all.")] Guid? sceneId = null)
    {
        await kiosks.RequireAsync(kioskId);

        AgentCaller.Unwrap(sceneId is Guid id ? await desk.StopSceneAsync(kioskId, id) : await desk.StopAllScenesAsync(kioskId));

        LightingDesk now = await GetAsync(kioskId);

        // A scene finishes a moment after it's told to stop, so give it one before saying what's running.
        for (int attempt = 0; attempt < 20 && now.Scenes.Any(x => x.Running && (sceneId is null || x.Id == sceneId)); attempt++)
        {
            await Task.Delay(50);
            now = await GetAsync(kioskId);
        }

        return now;
    }

    [McpServerTool(Name = "lanyard_lighting_scenes_get", Title = "Get a lighting scene", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("One scene with its steps and levels, and the automations that use it.")]
    public async Task<SceneInfo> GetSceneAsync(Guid sceneId)
    {
        DmxSceneDTO x = AgentCaller.Unwrap(await scenes.GetSceneByIdAsync(sceneId));

        return new SceneInfo(x.Id, x.ClientId, x.Name, x.IsRunning, x.Loop, x.IsMomentary, x.BpmSyncEnabled, x.KeyBindings,
            [.. (await StepsAsync(sceneId)).Select(s => new SceneStep(
                s.Id, s.StepNumber, s.Name, s.Duration.TotalSeconds, s.Beats, s.FadeTime.TotalSeconds,
                [.. s.ChannelValues.OrderBy(v => v.ChannelNumber).Select(v => new ChannelLevel(v.ChannelNumber, v.Value))]))],
            AgentCaller.Unwrap(await scenes.GetAutomationRulesUsingSceneAsync(sceneId)));
    }

    [McpServerTool(Name = "lanyard_lighting_scenes_add", Title = "Add a lighting scene", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds a scene to a kiosk. Then add its steps with lanyard_lighting_steps_save.")]
    public async Task<SceneInfo> AddSceneAsync(Guid kioskId, string name)
    {
        await kiosks.RequireAsync(kioskId);

        return await GetSceneAsync(AgentCaller.Unwrap(await scenes.CreateSceneAsync(kioskId, name)).Id);
    }

    [McpServerTool(Name = "lanyard_lighting_scenes_update", Title = "Change a lighting scene", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes a scene's name and how it plays. Only what you pass is changed. If it's running, changing how it plays stops it.")]
    public async Task<SceneInfo> UpdateSceneAsync(
        Guid sceneId,
        string? name = null,
        [Description("Start again after the last step.")] bool? loop = null,
        [Description("Only plays while its button is held down, then puts the lights back to what is underneath.")] bool? momentary = null,
        [Description("Steps last a number of beats of the music playing, not a number of seconds.")] bool? followsMusic = null,
        [Description("Keyboard shortcuts on the desk, such as a or f1. Replaces them all; an empty list removes them.")] string[]? keys = null)
    {
        DmxSceneDTO scene = AgentCaller.Unwrap(await scenes.GetSceneByIdAsync(sceneId));

        AgentCaller.Unwrap(await scenes.UpdateSceneAsync(new DmxScene
        {
            Id = scene.Id,
            ClientId = scene.ClientId,
            CreateByUserId = scene.CreateByUserId,
            Name = name ?? scene.Name,
            Loop = loop ?? scene.Loop,
            IsMomentary = momentary ?? scene.IsMomentary,
            BpmSyncEnabled = followsMusic ?? scene.BpmSyncEnabled,
            KeyBindings = keys is null ? scene.KeyBindings : Keys(keys)
        }));

        return await GetSceneAsync(sceneId);
    }

    [McpServerTool(Name = "lanyard_lighting_scenes_delete", Title = "Delete a lighting scene", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Deletes a scene, and stops it if it's running. This can't be undone.")]
    public async Task<RemovedItem> DeleteSceneAsync(Guid sceneId, [Description("Delete it although automations or shows use it. They stop working.")] bool evenIfUsed = false)
    {
        AgentCaller.Unwrap(await scenes.GetSceneByIdAsync(sceneId));
        IReadOnlyList<string> rules = AgentCaller.Unwrap(await scenes.GetAutomationRulesUsingSceneAsync(sceneId));

        if (rules.Count > 0 && !evenIfUsed)
        {
            throw new McpException($"These automations use it: {string.Join(", ", rules)}. Check with the person, then pass evenIfUsed true.");
        }

        await showCues.RefuseIfUsedAsync(SceneCueKind.Lights, sceneId, evenIfUsed);

        AgentCaller.Unwrap(await scenes.DeleteSceneAsync(sceneId));

        return new RemovedItem(sceneId, "Deleted.");
    }

    [McpServerTool(Name = "lanyard_lighting_steps_save", Title = "Add or change a scene's step", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds a step to the end of a scene, or changes one. Only what you pass is changed. Saving doesn't change the lights in the venue, but it stops the scene if it's running.")]
    public async Task<SceneInfo> SaveStepAsync(
        Guid sceneId,
        [Description("Leave out to add a step.")] Guid? stepId = null,
        [Description("When adding: start as a copy of this step, placed after it.")] Guid? copyFromStepId = null,
        string? name = null,
        [Description("How long it lasts. Up to 3600.")] double? seconds = null,
        [Description("How long it lasts when the scene follows the music. 0.25 to 64.")] double? beats = null,
        [Description("0 to 3600")] double? fadeSeconds = null,
        [Description("Levels to set. Others stay as they are unless replaceLevels is true.")] ChannelLevel[]? levels = null,
        [Description("Make these the step's only levels.")] bool replaceLevels = false,
        [Description("Channels this step should leave alone.")] int[]? removeChannels = null,
        [Description("Take the levels from what the lights are doing now. Don't pass levels as well.")] bool captureFromLights = false)
    {
        DmxSceneDTO scene = AgentCaller.Unwrap(await scenes.GetSceneByIdAsync(sceneId));
        List<DmxSceneStep> steps = await StepsAsync(sceneId);

        foreach (Guid id in new[] { stepId, copyFromStepId }.OfType<Guid>())
        {
            RequireStep(steps, id);
        }

        if (stepId is not null && copyFromStepId is not null)
        {
            throw new McpException("Pass stepId or copyFromStepId, not both.");
        }

        if (captureFromLights && levels is not null)
        {
            throw new McpException("Pass levels or captureFromLights, not both.");
        }

        if (replaceLevels && levels is null)
        {
            throw new McpException("replaceLevels needs levels.");
        }

        // All checked before anything is saved: the parts of a step are saved one at a time.
        TimeSpan? duration = Seconds(seconds, nameof(seconds), 0.001);
        TimeSpan? fade = Seconds(fadeSeconds, nameof(fadeSeconds), 0);
        List<DmxChannel>? wanted = captureFromLights ? await CaptureAsync(scene.ClientId) : levels is null ? null : Channels(levels);

        if (beats is double count && !(count is >= 0.25 and <= 64))
        {
            throw new McpException("beats must be from 0.25 to 64.");
        }

        if (name?.Trim() is { Length: > 60 })
        {
            throw new McpException("Keep the step's name to 60 characters.");
        }

        if (removeChannels?.Any(x => x is < 1 or > DmxService.UniverseSize) == true)
        {
            throw new McpException($"Channels go from 1 to {DmxService.UniverseSize}.");
        }

        Guid step = stepId
            ?? (copyFromStepId is Guid source
                ? AgentCaller.Unwrap(await scenes.DuplicateStepAsync(source)).Id
                : AgentCaller.Unwrap(await scenes.CreateSceneStepAsync(sceneId)).Id);

        if (name is not null)
        {
            AgentCaller.Unwrap(await scenes.RenameStepAsync(step, name.Trim()));
        }

        if (duration is TimeSpan lasts)
        {
            AgentCaller.Unwrap(await scenes.UpdateSceneStepDurationAsync(step, lasts));
        }

        if (beats is double beatCount)
        {
            AgentCaller.Unwrap(await scenes.UpdateSceneStepBeatsAsync(step, beatCount));
        }

        if (fade is TimeSpan fades)
        {
            AgentCaller.Unwrap(await scenes.UpdateSceneStepFadeAsync(step, fades));
        }

        if (wanted is not null)
        {
            AgentCaller.Unwrap(replaceLevels || captureFromLights
                ? await scenes.ReplaceStepChannelValuesAsync(step, wanted)
                : await scenes.SaveSceneStepChannelValuesAsync(step, wanted));
        }

        foreach (int channel in removeChannels ?? [])
        {
            AgentCaller.Unwrap(await scenes.ClearStepChannelAsync(step, channel));
        }

        return await GetSceneAsync(sceneId);
    }

    [McpServerTool(Name = "lanyard_lighting_steps_delete", Title = "Delete a scene's step", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Deletes a step from a scene, and stops the scene if it's running. This can't be undone.")]
    public async Task<SceneInfo> DeleteStepAsync(Guid sceneId, Guid stepId)
    {
        RequireStep(await StepsAsync(sceneId), stepId);
        AgentCaller.Unwrap(await scenes.DeleteSceneStepAsync(stepId));

        return await GetSceneAsync(sceneId);
    }

    [McpServerTool(Name = "lanyard_lighting_steps_reorder", Title = "Reorder a scene's steps", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Puts a scene's steps in the order given, and stops the scene if it's running. Pass every step's id.")]
    public async Task<SceneInfo> ReorderStepsAsync(Guid sceneId, Guid[] stepIds)
    {
        AgentCaller.Unwrap(await scenes.GetSceneByIdAsync(sceneId));
        AgentCaller.Unwrap(await scenes.ReorderStepsAsync(sceneId, stepIds));

        return await GetSceneAsync(sceneId);
    }

    private async Task<List<DmxSceneStep>> StepsAsync(Guid sceneId) => [.. AgentCaller.Unwrap(await scenes.GetSceneStepsAsync(sceneId)).OrderBy(x => x.StepNumber)];

    private static void RequireStep(List<DmxSceneStep> steps, Guid stepId)
    {
        if (!steps.Any(x => x.Id == stepId))
        {
            throw new McpException("That step isn't in this scene.");
        }
    }

    // As the editor's capture does: every channel that is up, and every channel a fixture uses, so a
    // light that is off is saved as off.
    private async Task<List<DmxChannel>> CaptureAsync(Guid kioskId)
    {
        HashSet<int> used = [.. AgentCaller.Unwrap(await fixtures.GetFixturesForClientAsync(kioskId))
            .SelectMany(x => Enumerable.Range(x.StartChannel, x.FixtureMode?.ChannelCount ?? 1))];

        return [.. AgentCaller.Unwrap(await desk.GetChannelsAsync(kioskId)).Where(x => x.Value > 0 || used.Contains(x.Address))
            .Select(x => new DmxChannel { Address = x.Address, Value = x.Value })];
    }

    private static List<DmxChannel> Channels(ChannelLevel[] levels) => [.. levels.Select(x => new DmxChannel
    {
        Address = x.Channel is >= 1 and <= DmxService.UniverseSize ? x.Channel : throw new McpException($"Channels go from 1 to {DmxService.UniverseSize}."),
        Value = Level(x.Value, "value")
    })];

    private static List<ChannelLevel> Levels(IEnumerable<DmxChannel> channels) => [.. channels.OrderBy(x => x.Address).Select(x => new ChannelLevel(x.Address, x.Value))];

    private static byte Level(int value, string name) => value is >= 0 and <= 255 ? (byte)value : throw new McpException($"{name} must be from 0 to 255.");

    private static TimeSpan? Seconds(double? value, string name, double least) => value switch
    {
        null => null,
        double seconds when seconds >= least && seconds <= 3600 => TimeSpan.FromSeconds(seconds),
        _ => throw new McpException($"{name} must be {(least > 0 ? "more than 0" : "from 0")} and no more than 3600.")
    };

    private static List<string> Keys(string[] keys)
    {
        List<string> wanted = [.. keys.Select(x => x == " " ? x : x.Trim().ToLowerInvariant()).Distinct()];

        return wanted.FirstOrDefault(x => x.Length == 0 || KeysNotAllowed.Contains(x)) is string bad
            ? throw new McpException($"\"{bad}\" can't be a shortcut.")
            : wanted;
    }
}
