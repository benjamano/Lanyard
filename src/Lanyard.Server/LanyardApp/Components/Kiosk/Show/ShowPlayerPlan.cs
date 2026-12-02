using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;

namespace Lanyard.App.Components.Kiosk.Show;

/// <summary>A video showPlayer.js puts into a host element the stage rendered.</summary>
/// <summary>
/// A video showPlayer.js puts into a host element the stage rendered. With <c>Keep</c> the host
/// already has this video playing (a held copy of the previous scene): it keeps playing, and only
/// its loop, volume and end reporting are brought up to date.
/// </summary>
public sealed record ShowVideoMount(string HostId, string Url, double Volume, bool Loop, string Fit, bool ReportsEnd, double SeekSeconds, bool Keep = false);

/// <summary>A file showPlayer.js fetches ahead, so the next scene starts without waiting for it.</summary>
public sealed record ShowPreload(string Url, string Kind);

/// <summary>Everything showPlayer.js needs to bring a scene on screen.</summary>
public sealed record ShowEnterPlan(
    string StageId,
    string? PreviousStageId,
    int Sequence,
    string Transition,
    int TransitionMilliseconds,
    bool ContinueBackground,
    bool Paused,
    IReadOnlyList<ShowVideoMount> Videos,
    IReadOnlyList<ShowPreload> Preload);

/// <summary>
/// Element ids and media URLs shared by <c>SceneStage</c> (which renders the hosts) and
/// <c>KioskDisplay</c> (which tells showPlayer.js what to put in them).
/// </summary>
public static class ShowPlayerPlan
{
    public static string StageId(int stage) => $"show-stage-{stage}";

    public static string BackgroundHostId(int stage) => $"show-bg-{stage}";

    /// <summary>
    /// By stage and slot rather than layer id, so a held copy of a scene (same content, new layer
    /// ids) keeps the elements, and the videos and cameras in them, that are already on screen.
    /// </summary>
    public static string LayerHostId(int stage, int slot) => $"show-layer-{stage}-{slot}";

    /// <summary>What a slot's elements are keyed on: the same content keeps the same elements.</summary>
    public static string SlotKey(int slot, ShowSceneLayer? layer) =>
        layer is null ? $"{slot}" : $"{slot}:{(int)layer.Kind}:{layer.SettingsJson}";

    /// <summary>The anonymous kiosk media URL for a file the show uses (KioskMediaController).</summary>
    public static string MediaUrl(Guid showId, Guid fileId) => $"/api/kiosk/shows/{showId:D}/media/{fileId:D}";

    /// <summary>
    /// Whether <paramref name="scene"/> is the scene already on screen coming round again: a show
    /// with one scene on repeat, or a skip back to the same scene. The kiosk leaves it where it is
    /// rather than drawing it afresh, which would restart its cameras, reload its dashboards and
    /// lose anything typed into a notes box every time the scene's duration ran out. A scene that
    /// moves on when its video ends is still drawn afresh, so the video plays again from the start.
    /// </summary>
    public static bool RepeatsScene(Guid previousShowId, ShowScene? previous, Guid showId, ShowScene scene) =>
        previous is not null
        && previousShowId == showId
        && previous.Id == scene.Id
        && scene.AdvanceKind != SceneAdvanceKind.VideoEnds;

    public static string TransitionName(SceneTransition transition) => transition switch
    {
        SceneTransition.Fade => "fade",
        SceneTransition.Slide => "slide",
        SceneTransition.Zoom => "zoom",
        _ => "cut",
    };

    /// <summary>
    /// The videos to start for <paramref name="scene"/> on <paramref name="stage"/>. The one whose
    /// end moves a "when the video ends" scene on reports its end. <paramref name="played"/> is how
    /// far into the scene playback already is, and <paramref name="backgroundPlayed"/> how far into
    /// its background video (longer, for a held copy of a video scene), for a page that joins
    /// part-way; zero otherwise.
    /// </summary>
    public static List<ShowVideoMount> Videos(Guid showId, ShowScene scene, int stage, TimeSpan played, TimeSpan? backgroundPlayed = null)
    {
        List<ShowVideoMount> videos = [];
        Guid? reportsEnd = scene.AdvanceKind == SceneAdvanceKind.VideoEnds ? ShowValidator.FindAdvanceVideo(scene) : null;
        double seek = Math.Max(0, played.TotalSeconds);
        double backgroundSeek = Math.Max(0, (backgroundPlayed ?? played).TotalSeconds);
        bool backgroundReports = false;

        if (scene.BackgroundKind == SceneBackgroundKind.Video && scene.BackgroundFileId is Guid background)
        {
            backgroundReports = reportsEnd == background;

            videos.Add(new ShowVideoMount(
                BackgroundHostId(stage),
                MediaUrl(showId, background),
                Math.Clamp(scene.BackgroundVolume, 0, 100) / 100.0,
                scene.BackgroundLoop && !backgroundReports,
                "cover",
                backgroundReports,
                backgroundSeek));
        }

        foreach (ShowSceneLayer layer in scene.Layers.Where(l => l.IsActive && l.Kind == SceneLayerKind.Video).OrderBy(l => l.Slot))
        {
            VideoLayerSettings settings = SceneLayerSettingsJson.Deserialize<VideoLayerSettings>(layer.SettingsJson);

            if (settings.FileId is not Guid fileId)
            {
                continue;
            }

            // Only the first matching video reports, so one end moves the scene on once.
            bool reports = !backgroundReports && reportsEnd == fileId && !videos.Any(v => v.ReportsEnd);

            videos.Add(new ShowVideoMount(
                LayerHostId(stage, layer.Slot),
                MediaUrl(showId, fileId),
                Math.Clamp(settings.Volume, 0, 100) / 100.0,
                settings.Loop && !reports,
                settings.Fit == SceneImageFit.Contain ? "contain" : "cover",
                reports,
                seek));
        }

        return videos;
    }

    /// <summary>The pictures and videos <paramref name="scene"/> will need, to fetch ahead.</summary>
    public static List<ShowPreload> Preload(Guid showId, ShowScene? scene)
    {
        List<ShowPreload> files = [];

        if (scene is null)
        {
            return files;
        }

        if (scene.BackgroundFileId is Guid background && scene.BackgroundKind is SceneBackgroundKind.Image or SceneBackgroundKind.Video)
        {
            files.Add(new ShowPreload(MediaUrl(showId, background), scene.BackgroundKind == SceneBackgroundKind.Video ? "video" : "image"));
        }

        foreach (ShowSceneLayer layer in scene.Layers.Where(l => l.IsActive))
        {
            switch (layer.Kind)
            {
                case SceneLayerKind.Image when SceneLayerSettingsJson.Deserialize<ImageLayerSettings>(layer.SettingsJson).FileId is Guid image:
                    files.Add(new ShowPreload(MediaUrl(showId, image), "image"));
                    break;
                case SceneLayerKind.Video when SceneLayerSettingsJson.Deserialize<VideoLayerSettings>(layer.SettingsJson).FileId is Guid video:
                    files.Add(new ShowPreload(MediaUrl(showId, video), "video"));
                    break;
                case SceneLayerKind.Slideshow:
                    foreach (Guid picture in SceneLayerSettingsJson.Deserialize<SlideshowLayerSettings>(layer.SettingsJson).FileIds ?? [])
                    {
                        files.Add(new ShowPreload(MediaUrl(showId, picture), "image"));
                    }

                    break;
            }
        }

        return [.. files.DistinctBy(f => f.Url)];
    }
}
