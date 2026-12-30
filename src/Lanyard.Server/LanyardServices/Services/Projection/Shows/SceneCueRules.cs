using Lanyard.Infrastructure.Models;

namespace Lanyard.Application.Services.Projection.Shows;

/// <summary>How a scene came to be on screen, which decides which of its cues fire.</summary>
public enum SceneStart
{
    /// <summary>The show reached it, or started on it.</summary>
    Reached,

    /// <summary>Someone pressed Next or Previous, or chose the scene.</summary>
    Asked,

    /// <summary>The screen picked up where it was: a triggered show handed it back, or the server restarted.</summary>
    PickedUp,
}

/// <summary>The rules for when a scene's cues fire. Pure, so they can be tested without a show running.</summary>
public static class SceneCueRules
{
    /// <summary>
    /// A scene that stays on screen as it comes round again (a one-scene show on repeat) hasn't
    /// started again, so nothing about its cues changes.
    /// </summary>
    public static bool Starts(SceneStart start, ShowScene? previous, ShowScene scene) =>
        start != SceneStart.Reached || !ProjectionProgramRunnerService.RepeatsScene(previous, scene);

    /// <summary>
    /// Whether a scene that has just started fires this cue. Picking a show back up puts the lights
    /// back, but doesn't play its sounds, or lights that run for a set time, again.
    /// </summary>
    public static bool Fires(SceneCue cue, SceneStart start) =>
        start != SceneStart.PickedUp || (cue.Kind == SceneCueKind.Lights && cue.LightsRun != SceneCueLightsRun.ForSeconds);

    /// <summary>
    /// For a show being picked up part-way: the lights an earlier scene set that should still be on,
    /// for each kiosk the current scene doesn't set itself.
    /// </summary>
    /// <param name="hasLooped">The show has been right round, so the scenes after this one came before it too.</param>
    public static List<SceneCue> LightsStillOn(IReadOnlyList<ShowScene> scenes, int index, bool hasLooped)
    {
        HashSet<Guid> settled = [.. Standing(scenes[index]).Select(c => c.KioskId!.Value)];
        List<SceneCue> still = [];
        int back = hasLooped ? scenes.Count - 1 : index;

        for (int i = 1; i <= back; i++)
        {
            ShowScene earlier = scenes[(index - i + scenes.Count) % scenes.Count];
            List<SceneCue> news = [.. Standing(earlier).Where(c => !settled.Contains(c.KioskId!.Value))];

            still.AddRange(news);
            settled.UnionWith(news.Select(c => c.KioskId!.Value));
        }

        return still;

        static IEnumerable<SceneCue> Standing(ShowScene scene) => SceneCues.Parse(scene.CuesJson)
            .Where(c => c is { Kind: SceneCueKind.Lights, LightsRun: SceneCueLightsRun.UntilNextCue, KioskId: not null });
    }

    /// <summary>
    /// Whether a screen may drive a kiosk. Shows belong to the whole company, so without this a show
    /// playing at one location could change the lights at another. A kiosk with no location set isn't
    /// limited, or cues would do nothing until every kiosk had one.
    /// </summary>
    public static bool CanReach(Guid screenKiosk, int? screenLocation, Guid targetKiosk, int? targetLocation) =>
        screenKiosk == targetKiosk || screenLocation is null || targetLocation is null || screenLocation == targetLocation;
}
