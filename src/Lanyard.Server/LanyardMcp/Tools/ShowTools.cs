using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Projection;
using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.VideoDevices;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record ShowListItem(Guid Id, string Name, string Description, int Scenes, string? PublishedAt, bool UnpublishedChanges);

public record ShowLayerSpec(
    [property: Description("The place in the layout, from 0. Full: 0 main. SplitLeftRight: 0 left, 1 right. LowerThird: 0 main, 1 bottom strip. "
        + "LShape: 0 main, 1 side, 2 bottom strip. PictureInPicture: 0 main, 1 inset. Grid2x2: 0 to 3, left to right then down.")] int Slot,
    [property: Description("Text, Title, Image, Video, Dashboard, Camera, Clock, Countdown, QrCode or Slideshow.")] string Kind,
    [property: Description("An object. Text: text, size (Auto, Small, Medium, Large, Huge), align (Centre, Left, Right), colour. Title: title, subtitle, align, colour. "
        + "Image: fileId, fit (Cover, Contain). Video: fileId, volume (0-100), loop, fit. Dashboard: dashboardId. Camera: videoDevice, enableAudio. "
        + "Clock: format (Time, TimeWithSeconds, DateAndTime), label, align, colour. Countdown: target (HH:mm:ss venue time), label, doneText, align, colour. "
        + "QrCode: url, caption. Slideshow: fileIds, secondsEach, fit. Colours are like #1a2b3c.")] JsonElement Settings,
    [property: Description("Keep the id lanyard_shows_get gave when changing a layer.")] Guid? Id = null);

public record ShowGameWait(
    [property: Description("GetReady, GameStarts, GameEnds or TimeLeftBelow.")] string Event,
    [property: Description("The kiosk that reads the laser tag game.")] Guid KioskId,
    [property: Description("Needed for TimeLeftBelow.")] int? SecondsLeft = null,
    [property: Description("Move on anyway after this long.")] int? GiveUpAfterMinutes = null);

public record ShowCondition(
    [property: Description("TimeWindow (start, end), DaysOfWeek (days), ClientGameStatus (kioskId, holds), DuringOpeningHours (locationId, holds) or PartyInProgress (locationId, room, holds).")] string Type,
    [property: Description("HH:mm")] string? Start = null,
    [property: Description("HH:mm")] string? End = null,
    string[]? Days = null,
    Guid? KioskId = null,
    int? LocationId = null,
    string? Room = null,
    [property: Description("true for in a game, open or party on; false for the opposite.")] bool Holds = true);

public record ShowCue(
    [property: Description("Lights, Clip or Music.")] string Kind,
    [property: Description("Where it happens. Leave out for the kiosk showing the scene; Lights always needs one.")] Guid? KioskId = null,
    [property: Description("The id of the DMX scene (from the same kiosk), audio clip or playlist, from lanyard_shows_cue_options. Leave out to pause the music.")] Guid? ItemId = null,
    [property: Description("Lights only: UntilNextCue, UntilSceneEnds or ForSeconds (seconds).")] string Runs = nameof(SceneCueLightsRun.UntilNextCue),
    [property: Description("1 to 600, for ForSeconds.")] int? Seconds = null,
    [property: Description("Music only: pause the music instead of playing a playlist.")] bool PauseMusic = false,
    [property: Description("Keep the id lanyard_shows_get gave when changing a cue.")] Guid? Id = null);

public record ShowSceneSpec(
    ShowLayerSpec[] Layers,
    string? Name = null,
    [property: Description("Full, SplitLeftRight, LowerThird, LShape, PictureInPicture or Grid2x2.")] string Layout = "Full",
    [property: Description("None, Colour, Image or Video.")] string Background = "None",
    [property: Description("Like #1a2b3c.")] string? BackgroundColour = null,
    Guid? BackgroundFileId = null,
    [property: Description("0 to 100")] int BackgroundVolume = 100,
    bool BackgroundLoop = true,
    [property: Description("Carry on the last scene's background without a break.")] bool ContinuePreviousBackground = false,
    [property: Description("Cut, Fade, Slide or Zoom.")] string Transition = "Cut",
    int TransitionMilliseconds = 600,
    [property: Description("What moves the show on: AfterTime (seconds), VideoEnds, GameEvent (waitForGame) or Manual.")] string Advance = "AfterTime",
    double Seconds = 10,
    ShowGameWait? WaitForGame = null,
    [property: Description("Only show the scene when all of these are true. Leave out to always show it.")] ShowCondition[]? OnlyWhen = null,
    [property: Description("Keep the id lanyard_shows_get gave when changing a scene.")] Guid? Id = null,
    [property: Description("Lights, audio clips and music the scene sets off in the venue each time it comes on. Up to 10. "
        + "Lights go back when the show ends, unless someone has changed them. Music that's already playing carries on.")] ShowCue[]? Cues = null);

public record ShowInfo(
    Guid Id, string Name, string Description, string? PublishedAt, bool UnpublishedChanges,
    [property: Description("Whether these are the published scenes screens play, or the draft.")] bool Published, List<ShowSceneSpec> Scenes);

public record CueTested(Guid CueId, string Message);

public record CueOption(Guid Id, string Name, [property: Description("For a DMX scene, the kiosk it runs on.")] Guid? KioskId = null);

public record CueOptionList(CueOption[] Kiosks, CueOption[] DmxScenes, CueOption[] Clips, CueOption[] Playlists);

public record ShowCamera(string VideoDevice, string KioskName, string Camera);

// The show studio: Admin and Manager. Shows belong to the company, not a location.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
public class ShowTools(
    IShowService shows,
    IProjectionProgramService programs,
    IProjectionProgramRunnerService runner,
    IClientService clients,
    ICompanyLocationService locations,
    IShowCueService cues,
    AgentCaller caller,
    AgentKiosks kiosks)
{
    // An unknown setting is refused, not dropped, so a misspelt one doesn't look saved.
    private static readonly JsonSerializerOptions StrictSettings = new(SceneLayerSettingsJson.Options) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    [McpServerTool(Name = "lanyard_shows_list", Title = "List shows", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The shows your company's kiosk screens can play.")]
    public async Task<List<ShowListItem>> ListAsync() =>
        [.. AgentCaller.Unwrap(await shows.GetShowSummariesAsync()).Select(x => new ShowListItem(x.Id, x.Name, x.Description, x.SceneCount, AgentKiosks.Local(x.PublishedUtc), x.HasUnpublishedChanges))];

    [McpServerTool(Name = "lanyard_shows_get", Title = "Get a show", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("One show's scenes, in order. Gives the draft being worked on, or what screens play if you ask for published.")]
    public async Task<ShowInfo> GetAsync(Guid showId, bool published = false)
    {
        ShowDetails details = await LoadAsync(showId);

        return Describe(details, published ? details.Published ?? throw new McpException("That show has never been published.") : details.Draft, published);
    }

    [McpServerTool(Name = "lanyard_shows_cameras", Title = "Cameras for shows", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The cameras and capture cards on your kiosks, with the videoDevice value a Camera layer needs.")]
    public async Task<List<ShowCamera>> CamerasAsync() =>
        [.. AgentCaller.Unwrap(await clients.GetAllActiveVideoDevicesWithClientNamesAsync())
            .Select(x => new ShowCamera(VideoDeviceParameterValue.Format(x.ClientId, x.DeviceName), x.ClientName, x.DeviceName))];

    [McpServerTool(Name = "lanyard_shows_add", Title = "Add a show", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Makes a new, unpublished show with no scenes, or a copy of another one. Screens can't use it until it's published.")]
    public async Task<ShowInfo> AddAsync(string name, string? description = null, [Description("A show to copy, unpublished changes included.")] Guid? copyFromShowId = null)
    {
        ProjectionProgram added = copyFromShowId is Guid source
            ? AgentCaller.Unwrap(await shows.DuplicateShowAsync(source, name))
            : AgentCaller.Unwrap(await shows.CreateShowAsync(name, description));

        if (copyFromShowId is not null && description is not null)
        {
            AgentCaller.Unwrap(await shows.RenameShowAsync(added.Id, name, description));
        }

        return await GetAsync(added.Id);
    }

    [McpServerTool(Name = "lanyard_shows_rename", Title = "Rename a show", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes a show's name or description. Only what you pass is changed; an empty description clears it.")]
    public async Task<ShowInfo> RenameAsync(Guid showId, string? name = null, string? description = null)
    {
        ShowDetails details = await LoadAsync(showId);
        AgentCaller.Unwrap(await shows.RenameShowAsync(showId, name ?? details.Show.Name, description ?? details.Show.Description));

        return await GetAsync(showId);
    }

    [McpServerTool(Name = "lanyard_shows_save_scenes", Title = "Change a show's scenes", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Replaces all the scenes in a show's draft. Get the show first and send back every scene you want to keep, with its id. "
        + "Screens keep playing the published version until lanyard_shows_publish. Files, dashboards and whatever its cues use must be your company's.")]
    public async Task<ShowInfo> SaveScenesAsync(Guid showId, ShowSceneSpec[] scenes)
    {
        ShowDetails details = await LoadAsync(showId);
        List<ShowScene> wanted = [];

        // Ids the draft doesn't have are left behind, so they can't clash with another show's.
        Dictionary<Guid, ShowScene> current = details.Draft.Scenes.ToDictionary(x => x.Id);

        for (int i = 0; i < scenes.Length; i++)
        {
            wanted.Add(await BuildAsync(scenes[i], i, scenes[i].Id is Guid id ? current.GetValueOrDefault(id) : null));
        }

        if (wanted.GroupBy(x => x.Id).Any(x => x.Count() > 1))
        {
            throw new McpException("Two scenes have the same id. Leave the id out of a copied scene.");
        }

        // Two layers saved under one id would leave only the last.
        if (wanted.Any(x => x.Layers.GroupBy(l => l.Id).Any(l => l.Count() > 1)))
        {
            throw new McpException("Two layers in a scene have the same id. Leave the id out of a copied layer.");
        }

        await CheckCamerasAsync(details.Draft, wanted);
        AgentCaller.Unwrap(await shows.SaveDraftAsync(showId, wanted));

        return await GetAsync(showId);
    }

    [McpServerTool(Name = "lanyard_shows_cue_options", Title = "What a show's cues can use", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The kiosks, DMX scenes, audio clips and playlists a scene's cues can use.")]
    public async Task<CueOptionList> GetCueOptionsAsync()
    {
        ShowCueOptions options = AgentCaller.Unwrap(await cues.GetOptionsAsync([]));

        return new CueOptionList(Describe(options.Kiosks), Describe(options.DmxScenes), Describe(options.Clips), Describe(options.Playlists));
    }

    [McpServerTool(Name = "lanyard_shows_test_cue", Title = "Try out a show's cue", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Runs one cue of a show's draft in the venue now: people there will see or hear it. Lights go back after a few seconds. "
        + "A clip plays through, and music stays as the cue sets it. A cue for the kiosk showing the scene runs wherever the show is playing.")]
    public async Task<CueTested> TestCueAsync(Guid showId, [Description("From lanyard_shows_get.")] Guid cueId)
    {
        ShowDetails details = await LoadAsync(showId);
        SceneCue cue = details.Draft.Scenes.SelectMany(x => SceneCues.Parse(x.CuesJson)).FirstOrDefault(x => x.Id == cueId)
            ?? throw new McpException("That show's draft has no such cue. See lanyard_shows_get.");

        AgentCaller.Unwrap(await cues.TestCueAsync(showId, cue));

        return new CueTested(cueId, "Done.");
    }

    [McpServerTool(Name = "lanyard_shows_publish", Title = "Publish a show", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Makes the draft the version screens play. Screens in the venue playing this show switch to it at their next scene.")]
    public async Task<ShowInfo> PublishAsync(Guid showId)
    {
        AgentCaller.Unwrap(await shows.PublishAsync(showId, await caller.GetUserIdAsync()));

        return await GetAsync(showId);
    }

    [McpServerTool(Name = "lanyard_shows_discard_changes", Title = "Discard a show's changes", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Throws away the draft's changes and goes back to the published version. This can't be undone.")]
    public async Task<ShowInfo> DiscardAsync(Guid showId)
    {
        AgentCaller.Unwrap(await shows.DiscardDraftAsync(showId));

        return await GetAsync(showId);
    }

    [McpServerTool(Name = "lanyard_shows_delete", Title = "Delete a show", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Deletes a show. Any screen in the venue playing it stops. This can't be undone.")]
    public async Task<RemovedItem> DeleteAsync(Guid showId)
    {
        await LoadAsync(showId);
        AgentCaller.Unwrap(await programs.DeleteProjectionProgramAsync(showId));

        foreach (ProjectionRunState playing in runner.GetRunningStates().Where(x => x.ProgramId == showId))
        {
            runner.Stop(playing.ClientId, playing.DisplayIndex);
            await clients.CloseTemporaryProjectionWindowOnClientAsync(playing.ClientId, playing.DisplayIndex);
        }

        return new RemovedItem(showId, "Deleted.");
    }

    private async Task<ShowDetails> LoadAsync(Guid showId) => AgentCaller.Unwrap(await shows.GetShowAsync(showId));

    private async Task<ShowScene> BuildAsync(ShowSceneSpec x, int order, ShowScene? existing)
    {
        string? wait = null;

        if (x.WaitForGame is ShowGameWait game)
        {
            wait = new GameWaitSettings(AgentCaller.ParseEnum<ProjectionGameEvent>(game.Event, "event"), game.KioskId, game.SecondsLeft, game.GiveUpAfterMinutes).ToJson();
        }

        if (!double.IsFinite(x.Seconds) || x.Seconds * 1000 > ShowValidator.MaxDurationMilliseconds)
        {
            throw new McpException($"Scene {order + 1}: seconds must be from 0.1 to 86400.");
        }

        return new ShowScene
        {
            Id = existing?.Id ?? Guid.NewGuid(),
            SortOrder = order,
            Name = x.Name,
            Layout = AgentCaller.ParseEnum<SceneLayout>(x.Layout, "layout"),
            BackgroundKind = AgentCaller.ParseEnum<SceneBackgroundKind>(x.Background, "background"),
            BackgroundColour = x.BackgroundColour,
            BackgroundFileId = x.BackgroundFileId,
            BackgroundVolume = x.BackgroundVolume,
            BackgroundLoop = x.BackgroundLoop,
            ContinuePreviousBackground = x.ContinuePreviousBackground,
            Transition = AgentCaller.ParseEnum<SceneTransition>(x.Transition, "transition"),
            TransitionMilliseconds = x.TransitionMilliseconds,
            AdvanceKind = AgentCaller.ParseEnum<SceneAdvanceKind>(x.Advance, "advance"),
            DurationMilliseconds = (int)Math.Round(x.Seconds * 1000),
            AdvanceSettingsJson = wait,
            ConditionsJson = await BuildConditionsAsync(x.OnlyWhen),
            CuesJson = BuildCues(x.Cues),
            Layers = [.. (x.Layers ?? []).Select(layer => new ShowSceneLayer
            {
                Id = layer.Id is Guid id && existing?.Layers.Any(l => l.Id == id) == true ? id : Guid.NewGuid(),
                Slot = layer.Slot,
                Kind = AgentCaller.ParseEnum<SceneLayerKind>(layer.Kind, "kind"),
                SettingsJson = ReadSettings(layer, order)
            })]
        };
    }

    private static string? BuildCues(ShowCue[]? wanted) => SceneCues.Serialize([.. (wanted ?? []).Select(x => new SceneCue
    {
        Id = x.Id ?? Guid.NewGuid(),
        Kind = AgentCaller.ParseEnum<SceneCueKind>(x.Kind, "kind"),
        KioskId = x.KioskId,
        ItemId = x.PauseMusic ? null : x.ItemId,
        LightsRun = AgentCaller.ParseEnum<SceneCueLightsRun>(x.Runs, "runs"),
        Seconds = x.Seconds ?? new SceneCue().Seconds,
        PausesMusic = x.PauseMusic
    })]);

    // Read as the kind's own settings and written again, so what's stored is what the screen expects.
    private static string ReadSettings(ShowLayerSpec layer, int scene)
    {
        string Read<T>() where T : new()
        {
            try
            {
                return SceneLayerSettingsJson.Serialize(layer.Settings.Deserialize<T>(StrictSettings) ?? new T());
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                throw new McpException($"Scene {scene + 1}: the {layer.Kind} settings aren't right. {ex.Message}");
            }
        }

        return AgentCaller.ParseEnum<SceneLayerKind>(layer.Kind, "kind") switch
        {
            SceneLayerKind.Text => Read<TextLayerSettings>(),
            SceneLayerKind.Title => Read<TitleLayerSettings>(),
            SceneLayerKind.Image => Read<ImageLayerSettings>(),
            SceneLayerKind.Video => Read<VideoLayerSettings>(),
            SceneLayerKind.Dashboard => Read<DashboardLayerSettings>(),
            SceneLayerKind.Camera => Read<CameraLayerSettings>(),
            SceneLayerKind.Clock => Read<ClockLayerSettings>(),
            SceneLayerKind.Countdown => Read<CountdownLayerSettings>(),
            SceneLayerKind.QrCode => Read<QrCodeLayerSettings>(),
            SceneLayerKind.Slideshow => Read<SlideshowLayerSettings>(),
            _ => throw new McpException("That kind of layer isn't supported.")
        };
    }

    // The save checks files, dashboards and laser kiosks, but not cameras: the studio only offers
    // your own, and keeps one that's unplugged.
    private async Task CheckCamerasAsync(ShowRevision draft, List<ShowScene> scenes)
    {
        List<string> wanted = CamerasIn(scenes);

        if (wanted.Count == 0)
        {
            return;
        }

        List<string> allowed = [.. CamerasIn(draft.Scenes), .. (await CamerasAsync()).Select(x => x.VideoDevice)];

        if (wanted.FirstOrDefault(x => !allowed.Contains(x)) is string unknown)
        {
            throw new McpException($"There is no camera \"{unknown}\". See lanyard_shows_cameras.");
        }
    }

    private static List<string> CamerasIn(IEnumerable<ShowScene> scenes) =>
        [.. scenes.SelectMany(x => x.Layers).Where(x => x.Kind == SceneLayerKind.Camera)
            .Select(x => SceneLayerSettingsJson.Deserialize<CameraLayerSettings>(x.SettingsJson).VideoDevice).OfType<string>().Where(x => x.Length > 0)];

    private async Task<string?> BuildConditionsAsync(ShowCondition[]? conditions)
    {
        List<AutomationRuleCondition> built = [];

        foreach (ShowCondition x in conditions ?? [])
        {
            AutomationConditionType type = AgentCaller.ParseEnum<AutomationConditionType>(x.Type, "type");

            string parameters = type switch
            {
                AutomationConditionType.TimeWindow => AutomationConditionParameters.Serialize(new TimeWindowConditionParameters(
                    AgentCaller.ParseTime(x.Start ?? string.Empty, "start"), AgentCaller.ParseTime(x.End ?? string.Empty, "end"))),
                AutomationConditionType.DaysOfWeek => AutomationConditionParameters.Serialize(new DaysOfWeekConditionParameters(
                    AutomationScheduleDays.Serialize((x.Days ?? []).Select(d => AgentCaller.ParseEnum<DayOfWeek>(d, "days"))))),
                AutomationConditionType.ClientGameStatus => AutomationConditionParameters.Serialize(new ClientGameStatusConditionParameters(
                    (await kiosks.RequireAsync(x.KioskId ?? Guid.Empty)).Id, x.Holds)),
                AutomationConditionType.DuringOpeningHours => AutomationConditionParameters.Serialize(new OpeningHoursConditionParameters(
                    await RequireLocationAsync(x.LocationId), x.Holds)),
                AutomationConditionType.PartyInProgress => AutomationConditionParameters.Serialize(new PartyInProgressConditionParameters(
                    await RequireLocationAsync(x.LocationId), string.IsNullOrWhiteSpace(x.Room) ? null : x.Room.Trim(), x.Holds)),
                _ => throw new McpException("That condition isn't supported.")
            };

            built.Add(new AutomationRuleCondition { Id = Guid.NewGuid(), ConditionType = type, ParametersJson = parameters, SortOrder = built.Count, IsActive = true });
        }

        return WidgetShowConditions.Serialize(built);
    }

    // The studio offers a Manager all of the company's locations here, not just their own.
    private async Task<int> RequireLocationAsync(int? locationId)
    {
        int? companyId = (await caller.GetScopeAsync()).CompanyId;

        return AgentCaller.Unwrap(await locations.GetLocationsAsync(companyId)).Any(x => x.Id == locationId && x.CompanyId == companyId)
            ? locationId!.Value
            : throw new McpException("That condition needs the id of one of your company's locations.");
    }

    private static ShowInfo Describe(ShowDetails details, ShowRevision revision, bool published) => new(
        details.Show.Id, details.Show.Name, details.Show.Description, AgentKiosks.Local(details.Published?.PublishedUtc), details.HasUnpublishedChanges, published,
        [.. revision.Scenes.Where(x => x.IsActive).OrderBy(x => x.SortOrder).Select(Describe)]);

    private static ShowSceneSpec Describe(ShowScene x) => new(
        [.. x.Layers.Where(l => l.IsActive).OrderBy(l => l.Slot).Select(l => new ShowLayerSpec(l.Slot, l.Kind.ToString(), Settings(l.SettingsJson), l.Id))],
        x.Name, x.Layout.ToString(), x.BackgroundKind.ToString(), x.BackgroundColour, x.BackgroundFileId, x.BackgroundVolume, x.BackgroundLoop,
        x.ContinuePreviousBackground, x.Transition.ToString(), x.TransitionMilliseconds, x.AdvanceKind.ToString(), x.DurationMilliseconds / 1000d,
        GameWaitSettings.ParseJson(x.AdvanceSettingsJson) is { IsSuccess: true, Data: GameWaitSettings wait }
            ? new ShowGameWait(wait.Event.ToString(), wait.KioskClientId, wait.SecondsLeft, wait.GiveUpAfterMinutes) : null,
        WidgetShowConditions.Parse(x.ConditionsJson) is { Count: > 0 } conditions ? [.. conditions.Select(Describe)] : null,
        x.Id,
        SceneCues.Parse(x.CuesJson) is { Count: > 0 } sceneCues ? [.. sceneCues.Select(Describe)] : null);

    private static CueOption[] Describe(IReadOnlyList<CueItem> items) => [.. items.Select(x => new CueOption(x.Id, x.Name, x.KioskId))];

    private static ShowCue Describe(SceneCue x) => new(
        x.Kind.ToString(), x.KioskId, x.ItemId, x.LightsRun.ToString(),
        x is { Kind: SceneCueKind.Lights, LightsRun: SceneCueLightsRun.ForSeconds } ? x.Seconds : null, x.PausesMusic, x.Id);

    private static JsonElement Settings(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<JsonElement>(json);
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(new { });
        }
    }

    private static ShowCondition Describe(AutomationRuleCondition x) => x.ConditionType switch
    {
        AutomationConditionType.TimeWindow when AutomationConditionParameters.TryParse(x.ParametersJson, out TimeWindowConditionParameters? p) =>
            new(x.ConditionType.ToString(), Start: p.Start.ToString("HH:mm"), End: p.End.ToString("HH:mm")),
        AutomationConditionType.DaysOfWeek when AutomationConditionParameters.TryParse(x.ParametersJson, out DaysOfWeekConditionParameters? p)
            && AutomationScheduleDays.TryParse(p.Days, out List<DayOfWeek> days) =>
            new(x.ConditionType.ToString(), Days: [.. days.Select(d => d.ToString())]),
        AutomationConditionType.ClientGameStatus when AutomationConditionParameters.TryParse(x.ParametersJson, out ClientGameStatusConditionParameters? p) =>
            new(x.ConditionType.ToString(), KioskId: p.ClientId, Holds: p.InGame),
        AutomationConditionType.DuringOpeningHours when AutomationConditionParameters.TryParse(x.ParametersJson, out OpeningHoursConditionParameters? p) =>
            new(x.ConditionType.ToString(), LocationId: p.LocationId, Holds: p.Open),
        AutomationConditionType.PartyInProgress when AutomationConditionParameters.TryParse(x.ParametersJson, out PartyInProgressConditionParameters? p) =>
            new(x.ConditionType.ToString(), LocationId: p.LocationId, Room: p.Room, Holds: p.InProgress),
        _ => new("Unreadable")
    };
}
