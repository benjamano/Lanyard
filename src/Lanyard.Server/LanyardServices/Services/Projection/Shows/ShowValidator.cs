using System.Text.RegularExpressions;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;

namespace Lanyard.Application.Services.Projection.Shows;

/// <summary>
/// The rules a show's scenes must meet to save. Pure: checks that need the database (that files,
/// dashboards and laser kiosks belong to the company) are done by <see cref="ShowService"/> on
/// the ids <see cref="ReferencedIds"/> collects.
/// </summary>
public static partial class ShowValidator
{
    public const int MaxScenes = 200;
    public const int MinDurationMilliseconds = 100;
    public const int MaxDurationMilliseconds = 24 * 60 * 60 * 1000;
    public const int MaxTransitionMilliseconds = 3000;
    public const int MaxTextLength = 500;
    public const int MaxSlideshowPictures = 50;
    public const int MaxCues = 10;
    public const int MaxCueSeconds = 600;

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex HexColour();

    public static Result<bool> Validate(IReadOnlyList<ShowScene> scenes)
    {
        List<ShowScene> active = scenes.Where(s => s.IsActive).OrderBy(s => s.SortOrder).ToList();

        if (active.Count > MaxScenes)
        {
            return Result<bool>.Fail($"A show can have at most {MaxScenes} scenes.");
        }

        for (int i = 0; i < active.Count; i++)
        {
            string? error = ValidateScene(active[i]);

            if (error is not null)
            {
                return Result<bool>.Fail($"Scene {i + 1}{(string.IsNullOrWhiteSpace(active[i].Name) ? string.Empty : $" ({active[i].Name})")}: {error}");
            }
        }

        return Result<bool>.Ok(true);
    }

    private static string? ValidateScene(ShowScene scene)
    {
        if (!Enum.IsDefined(scene.Layout))
        {
            return "choose a layout.";
        }

        if (scene.Name is { Length: > 100 })
        {
            return "the name can be at most 100 characters.";
        }

        if (!Enum.IsDefined(scene.BackgroundKind) || !Enum.IsDefined(scene.Transition) || !Enum.IsDefined(scene.AdvanceKind))
        {
            return "a setting isn't one the screen knows.";
        }

        if (scene.BackgroundColour is not null && !HexColour().IsMatch(scene.BackgroundColour))
        {
            return "the background colour must be a colour like #1a2b3c.";
        }

        if (scene.BackgroundKind is SceneBackgroundKind.Image or SceneBackgroundKind.Video && scene.BackgroundFileId is null)
        {
            return scene.BackgroundKind == SceneBackgroundKind.Image ? "choose the background image." : "choose the background video.";
        }

        if (scene.BackgroundVolume is < 0 or > 100)
        {
            return "the volume must be from 0 to 100.";
        }

        if (scene.TransitionMilliseconds < 0 || scene.TransitionMilliseconds > MaxTransitionMilliseconds)
        {
            return $"the transition can last at most {MaxTransitionMilliseconds / 1000} seconds.";
        }

        if (scene.DurationMilliseconds < MinDurationMilliseconds || scene.DurationMilliseconds > MaxDurationMilliseconds)
        {
            return "the time on screen must be from 0.1 seconds to 24 hours.";
        }

        List<ShowSceneLayer> layers = scene.Layers.Where(l => l.IsActive).ToList();

        foreach (ShowSceneLayer layer in layers)
        {
            if (!SceneLayouts.IsValidSlot(scene.Layout, layer.Slot))
            {
                return "something is placed in a slot this layout doesn't have.";
            }

            if (!Enum.IsDefined(layer.Kind))
            {
                return "a slot holds something the screen can't show.";
            }

            string? layerError = ValidateLayer(layer);

            if (layerError is not null)
            {
                return layerError;
            }
        }

        if (layers.GroupBy(l => l.Slot).Any(g => g.Count() > 1))
        {
            return "each slot can hold one thing.";
        }

        if (!string.IsNullOrWhiteSpace(scene.ConditionsJson)
            && AutomationRuleService.ValidateConditions(WidgetShowConditions.Parse(scene.ConditionsJson)) is string conditionError)
        {
            return $"\"show only when\": {conditionError}";
        }

        if (scene.AdvanceKind == SceneAdvanceKind.VideoEnds && FindAdvanceVideo(scene) is null)
        {
            return "\"when the video ends\" needs a background video or a video in a slot.";
        }

        if (scene.AdvanceKind == SceneAdvanceKind.GameEvent)
        {
            Result<GameWaitSettings> wait = GameWaitSettings.ParseJson(scene.AdvanceSettingsJson);

            if (!wait.IsSuccess)
            {
                return wait.Error;
            }
        }

        return ValidateCues(scene.CuesJson);
    }

    private static string? ValidateCues(string? cuesJson)
    {
        if (!SceneCues.TryParse(cuesJson, out List<SceneCue> cues))
        {
            return "its cues couldn't be read. Remove them and add them again.";
        }

        if (cues.Count > MaxCues)
        {
            return $"a scene can have at most {MaxCues} cues.";
        }

        if (cues.Any(c => c.Id == Guid.Empty) || cues.DistinctBy(c => c.Id).Count() != cues.Count)
        {
            return "two of its cues are the same one. Remove one of them.";
        }

        return cues.Select(ValidateCue).FirstOrDefault(e => e is not null);
    }

    /// <summary>What a cue still needs, or null. Reads on from the name of its scene.</summary>
    public static string? ValidateCue(SceneCue cue) => cue.Kind switch
    {
        SceneCueKind.Lights when cue.KioskId is null => "choose the kiosk for its lights cue.",
        SceneCueKind.Lights when cue.ItemId is null => "choose the DMX scene for its lights cue.",
        SceneCueKind.Lights when !Enum.IsDefined(cue.LightsRun) => "choose how long its lights cue runs.",
        SceneCueKind.Lights when cue.LightsRun == SceneCueLightsRun.ForSeconds && cue.Seconds is < 1 or > MaxCueSeconds =>
            $"a lights cue can run for 1 to {MaxCueSeconds} seconds.",
        SceneCueKind.Clip when cue.ItemId is null => "choose the audio clip for its cue.",
        SceneCueKind.Music when !cue.PausesMusic && cue.ItemId is null => "choose the playlist for its music cue.",
        SceneCueKind.Lights or SceneCueKind.Clip or SceneCueKind.Music => null,
        _ => "one of its cues isn't a kind Lanyard knows.",
    };

    private static string? ValidateLayer(ShowSceneLayer layer)
    {
        switch (layer.Kind)
        {
            case SceneLayerKind.Text:
                TextLayerSettings text = SceneLayerSettingsJson.Deserialize<TextLayerSettings>(layer.SettingsJson);
                return (text.Text ?? string.Empty).Length > MaxTextLength ? $"text can be at most {MaxTextLength} characters."
                    : BadColour(text.Colour);

            case SceneLayerKind.Title:
                TitleLayerSettings title = SceneLayerSettingsJson.Deserialize<TitleLayerSettings>(layer.SettingsJson);
                return (title.Title ?? string.Empty).Length > MaxTextLength || (title.Subtitle ?? string.Empty).Length > MaxTextLength ? $"text can be at most {MaxTextLength} characters."
                    : BadColour(title.Colour);

            case SceneLayerKind.Image:
                return SceneLayerSettingsJson.Deserialize<ImageLayerSettings>(layer.SettingsJson).FileId is null ? "choose the image." : null;

            case SceneLayerKind.Video:
                VideoLayerSettings video = SceneLayerSettingsJson.Deserialize<VideoLayerSettings>(layer.SettingsJson);
                return video.FileId is null ? "choose the video."
                    : video.Volume is < 0 or > 100 ? "the volume must be from 0 to 100." : null;

            case SceneLayerKind.Dashboard:
                return SceneLayerSettingsJson.Deserialize<DashboardLayerSettings>(layer.SettingsJson).DashboardId is null ? "choose the dashboard." : null;

            case SceneLayerKind.Camera:
                return string.IsNullOrWhiteSpace(SceneLayerSettingsJson.Deserialize<CameraLayerSettings>(layer.SettingsJson).VideoDevice) ? "choose the camera." : null;

            case SceneLayerKind.Clock:
                ClockLayerSettings clock = SceneLayerSettingsJson.Deserialize<ClockLayerSettings>(layer.SettingsJson);
                return !Enum.IsDefined(clock.Format) ? "choose how the clock looks."
                    : (clock.Label ?? string.Empty).Length > MaxTextLength ? $"text can be at most {MaxTextLength} characters."
                    : BadColour(clock.Colour);

            case SceneLayerKind.Countdown:
                CountdownLayerSettings countdown = SceneLayerSettingsJson.Deserialize<CountdownLayerSettings>(layer.SettingsJson);
                return (countdown.Label ?? string.Empty).Length > MaxTextLength || (countdown.DoneText ?? string.Empty).Length > MaxTextLength
                    ? $"text can be at most {MaxTextLength} characters."
                    : BadColour(countdown.Colour);

            case SceneLayerKind.QrCode:
                QrCodeLayerSettings qr = SceneLayerSettingsJson.Deserialize<QrCodeLayerSettings>(layer.SettingsJson);
                return !Uri.TryCreate(qr.Url?.Trim(), UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
                    ? "the QR code needs a web address starting https://."
                    : qr.Url!.Length > MaxTextLength || (qr.Caption ?? string.Empty).Length > MaxTextLength ? $"text can be at most {MaxTextLength} characters." : null;

            case SceneLayerKind.Slideshow:
                SlideshowLayerSettings slides = SceneLayerSettingsJson.Deserialize<SlideshowLayerSettings>(layer.SettingsJson);
                return (slides.FileIds ?? []).Count == 0 ? "choose the pictures for the slideshow."
                    : slides.FileIds!.Count > MaxSlideshowPictures ? $"a slideshow can have at most {MaxSlideshowPictures} pictures."
                    : slides.SecondsEach is < 2 or > 600 ? "each picture shows for 2 seconds to 10 minutes." : null;

            default:
                return null;
        }
    }

    private static string? BadColour(string? colour) =>
        colour is not null && !HexColour().IsMatch(colour) ? "the text colour must be a colour like #1a2b3c." : null;

    /// <summary>
    /// The video whose end moves a VideoEnds scene on: the background video, or else the first
    /// video layer by slot. Null when the scene has none.
    /// </summary>
    public static Guid? FindAdvanceVideo(ShowScene scene)
    {
        if (scene.BackgroundKind == SceneBackgroundKind.Video && scene.BackgroundFileId is Guid background)
        {
            return background;
        }

        return scene.Layers
            .Where(l => l.IsActive && l.Kind == SceneLayerKind.Video)
            .OrderBy(l => l.Slot)
            .Select(l => SceneLayerSettingsJson.Deserialize<VideoLayerSettings>(l.SettingsJson).FileId)
            .FirstOrDefault(id => id is not null);
    }

    public sealed record ShowReferences(HashSet<Guid> FileIds, HashSet<Guid> DashboardIds, HashSet<Guid> LaserKioskIds, List<SceneCue> Cues);

    /// <summary>Everything the scenes point at, for the company check.</summary>
    public static ShowReferences ReferencedIds(IEnumerable<ShowScene> scenes)
    {
        ShowReferences refs = new([], [], [], []);

        foreach (ShowScene scene in scenes.Where(s => s.IsActive))
        {
            refs.Cues.AddRange(SceneCues.Parse(scene.CuesJson));

            if (scene.BackgroundKind is SceneBackgroundKind.Image or SceneBackgroundKind.Video && scene.BackgroundFileId is Guid bg)
            {
                refs.FileIds.Add(bg);
            }

            if (scene.AdvanceKind == SceneAdvanceKind.GameEvent && GameWaitSettings.ParseJson(scene.AdvanceSettingsJson) is { IsSuccess: true } wait)
            {
                refs.LaserKioskIds.Add(wait.Data!.KioskClientId);
            }

            foreach (ShowSceneLayer layer in scene.Layers.Where(l => l.IsActive))
            {
                switch (layer.Kind)
                {
                    case SceneLayerKind.Image when SceneLayerSettingsJson.Deserialize<ImageLayerSettings>(layer.SettingsJson).FileId is Guid image:
                        refs.FileIds.Add(image);
                        break;
                    case SceneLayerKind.Video when SceneLayerSettingsJson.Deserialize<VideoLayerSettings>(layer.SettingsJson).FileId is Guid video:
                        refs.FileIds.Add(video);
                        break;
                    case SceneLayerKind.Slideshow:
                        foreach (Guid picture in SceneLayerSettingsJson.Deserialize<SlideshowLayerSettings>(layer.SettingsJson).FileIds ?? [])
                        {
                            refs.FileIds.Add(picture);
                        }

                        break;
                    case SceneLayerKind.Dashboard when SceneLayerSettingsJson.Deserialize<DashboardLayerSettings>(layer.SettingsJson).DashboardId is Guid dashboard:
                        refs.DashboardIds.Add(dashboard);
                        break;
                }
            }
        }

        return refs;
    }
}
