using System.Text.Json;
using Lanyard.Shared.Projection.Shows;

namespace Lanyard.Infrastructure.Models;

public enum SceneCueKind
{
    Lights = 1,
    Clip = 2,
    Music = 3,
}

/// <summary>How long a lights cue's DMX scene runs.</summary>
public enum SceneCueLightsRun
{
    /// <summary>It carries on through the scenes after this one, until one of them changes the lights.</summary>
    UntilNextCue = 1,
    UntilSceneEnds = 2,
    ForSeconds = 3,
}

/// <summary>Something a show's scene sets off when it starts: a DMX scene, an audio clip, or music.</summary>
public sealed record SceneCue
{
    /// <summary>Kept when the show is published or copied, so a problem with a cue can be followed.</summary>
    public Guid Id { get; init; }

    public SceneCueKind Kind { get; init; }

    /// <summary>The kiosk it happens on. Null is whichever kiosk is showing the scene; lights always name one.</summary>
    public Guid? KioskId { get; init; }

    /// <summary>The DMX scene, audio clip or playlist. Null for a music cue that pauses.</summary>
    public Guid? ItemId { get; init; }

    public SceneCueLightsRun LightsRun { get; init; } = SceneCueLightsRun.UntilNextCue;

    /// <summary>For lights that run for a set time.</summary>
    public int Seconds { get; init; } = 5;

    public bool PausesMusic { get; init; }
}

/// <summary>Reads and writes <see cref="ShowScene.CuesJson"/>.</summary>
public static class SceneCues
{
    /// <summary>The scene's cues. Settings that can't be read give none, so a show still plays.</summary>
    public static List<SceneCue> Parse(string? json) => TryParse(json, out List<SceneCue> cues) ? cues : [];

    public static bool TryParse(string? json, out List<SceneCue> cues)
    {
        cues = [];

        if (string.IsNullOrWhiteSpace(json))
        {
            return true;
        }

        try
        {
            List<SceneCue?>? read = JsonSerializer.Deserialize<List<SceneCue?>>(json, SceneLayerSettingsJson.Options);

            if (read is null || read.Any(c => c is null))
            {
                return false;
            }

            cues = [.. read.OfType<SceneCue>()];
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>For a copy of a scene in the same show, so the two scenes' cues can be told apart.</summary>
    public static string? WithNewIds(string? json) =>
        TryParse(json, out List<SceneCue> cues) ? Serialize([.. cues.Select(c => c with { Id = Guid.NewGuid() })]) : json;

    /// <summary>Null when there are none, so a scene without cues stores nothing.</summary>
    public static string? Serialize(IReadOnlyCollection<SceneCue> cues) =>
        cues.Count == 0 ? null : JsonSerializer.Serialize(cues, SceneLayerSettingsJson.Options);
}
