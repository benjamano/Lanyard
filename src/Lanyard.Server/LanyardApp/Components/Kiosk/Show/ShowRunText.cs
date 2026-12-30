using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;

namespace Lanyard.App.Components.Kiosk.Show;

/// <summary>How the live control, the status widget and the debug overlay describe what's on screen.</summary>
public static class ShowRunText
{
    /// <summary>"Scene 2 of 5: Welcome", or the scene's contents when it has no name.</summary>
    public static string SceneLine(ProjectionRunState run) =>
        run.CurrentScene is ShowScene scene
            ? $"Scene {run.CurrentStepIndex + 1} of {run.Scenes.Count}: {SceneLabel(scene)}"
            : run.StepSequence > 0 ? "Nothing to show right now: no scene's conditions hold" : "Starting…";

    public static string SceneLabel(ShowScene scene)
    {
        if (!string.IsNullOrWhiteSpace(scene.Name))
        {
            return scene.Name;
        }

        ShowSceneLayer? first = scene.Layers.Where(l => l.IsActive).OrderBy(l => l.Slot).FirstOrDefault();

        return first?.Kind switch
        {
            SceneLayerKind.Text => Truncate(SceneLayerSettingsJson.Deserialize<TextLayerSettings>(first.SettingsJson).Text),
            SceneLayerKind.Title => Truncate(SceneLayerSettingsJson.Deserialize<TitleLayerSettings>(first.SettingsJson).Title),
            SceneLayerKind.Image => "Picture",
            SceneLayerKind.Video => "Video",
            SceneLayerKind.Dashboard => "Dashboard",
            SceneLayerKind.Camera => "Live camera",
            SceneLayerKind.Clock => "Clock",
            SceneLayerKind.Countdown => "Countdown",
            SceneLayerKind.QrCode => "QR code",
            SceneLayerKind.Slideshow => "Slideshow",
            _ => scene.BackgroundKind == SceneBackgroundKind.Video ? "Video" : "Scene",
        };
    }

    /// <summary>What moves the scene on, when it isn't just a time (game waits have their own line).</summary>
    public static string? AdvanceNote(ProjectionRunState run) => run.CurrentScene?.AdvanceKind switch
    {
        SceneAdvanceKind.VideoEnds => "Plays until the video ends, then moves on",
        SceneAdvanceKind.Manual => "Stays on screen until someone presses Next",
        _ => null,
    };

    public static int Progress(ProjectionRunState run) =>
        run.Scenes.Count == 0 ? 0 : (int)Math.Round((run.CurrentStepIndex + 1) / (double)run.Scenes.Count * 100);

    private static string Truncate(string? text)
    {
        string flat = (text ?? string.Empty).ReplaceLineEndings(" ").Trim();
        return flat.Length == 0 ? "Text" : flat.Length > 40 ? flat[..40] + "…" : flat;
    }
}
