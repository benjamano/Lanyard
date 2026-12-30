using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.Models;

namespace Lanyard.App.Components.Shows;

/// <summary>How a scene's cues are put on screen.</summary>
public static class SceneCueText
{
    public const string ShowingKiosk = "The kiosk showing the scene";

    public static string Icon(SceneCueKind kind) => kind switch
    {
        SceneCueKind.Lights => "lightbulb",
        SceneCueKind.Clip => "speaker",
        _ => "eighth-notes",
    };

    public static string KindName(SceneCueKind kind) => kind switch
    {
        SceneCueKind.Lights => "Lights",
        SceneCueKind.Clip => "Audio clip",
        _ => "Music",
    };

    public static string Name(SceneCue cue, ShowCueOptions options)
    {
        if (cue is { Kind: SceneCueKind.Music, PausesMusic: true })
        {
            return "Pause the music";
        }

        string? item = options.For(cue.Kind).FirstOrDefault(i => i.Id == cue.ItemId)?.Name;

        return item is null ? KindName(cue.Kind) : cue.Kind == SceneCueKind.Music ? $"Play {item}" : item;
    }

    public static string Meta(SceneCue cue, ShowCueOptions options)
    {
        string kiosk = cue.KioskId is Guid id
            ? options.Kiosks.FirstOrDefault(k => k.Id == id)?.Name ?? "Kiosk no longer available"
            : cue.Kind == SceneCueKind.Lights ? "No kiosk chosen" : ShowingKiosk;

        return cue.Kind != SceneCueKind.Lights ? kiosk : $"{kiosk}, {cue.LightsRun switch
        {
            SceneCueLightsRun.UntilSceneEnds => "until this scene ends",
            SceneCueLightsRun.ForSeconds => cue.Seconds == 1 ? "for 1 second" : $"for {cue.Seconds} seconds",
            _ => "until the next lights cue",
        }}";
    }

    /// <summary>What's wrong with it, if what it runs has been deleted.</summary>
    public static string? Problem(SceneCue cue, ShowCueOptions options) =>
        options.For(cue.Kind).FirstOrDefault(i => i.Id == cue.ItemId) is { IsDeleted: true }
            ? cue.Kind switch
            {
                SceneCueKind.Lights => "This DMX scene was deleted. Choose another.",
                SceneCueKind.Clip => "This audio clip was deleted. Choose another.",
                _ => "This playlist was deleted. Choose another.",
            }
            : null;

    /// <summary>The kinds of cue a scene has, in words, for the filmstrip.</summary>
    public static string Summary(IEnumerable<SceneCue> cues) =>
        "Sets off " + string.Join(", ", cues.Select(c => c.Kind).Distinct().Order().Select(k => KindName(k).ToLowerInvariant()));

    /// <summary>For a delete confirmation: the shows it would stop working in, or null when there are none.</summary>
    public static string? UsedBy(IReadOnlyList<string>? shows) =>
        shows is null || shows.Count == 0 ? null
        : shows.Count == 1 ? $" A cue in the show {shows[0]} uses it and will stop working."
        : $" Cues in these shows use it and will stop working: {string.Join(", ", shows)}.";
}
