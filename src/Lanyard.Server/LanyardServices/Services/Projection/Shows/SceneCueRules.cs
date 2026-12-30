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
    /// <summary>A show can't start another show: two could set each other off for ever.</summary>
    public static bool IsAllowed(string actionType) => actionType is
        AutomationActionTypes.DmxSceneControl or AutomationActionTypes.PlayAudioClip or AutomationActionTypes.MusicControl;

    /// <summary>
    /// Whether a cue of this type fires. A scene that stays on screen as it comes round again (a
    /// one-scene show on repeat) hasn't started again, so nothing fires. Picking a show back up puts
    /// the lights back, but doesn't play its sounds, or lights that run for a set time, again.
    /// </summary>
    /// <param name="runsForSetTime">The cue's lights stop by themselves, such as a two-second strobe.</param>
    public static bool Fires(string actionType, bool runsForSetTime, SceneStart start, ShowScene? previous, ShowScene scene)
    {
        if (!IsAllowed(actionType))
        {
            return false;
        }

        return start switch
        {
            SceneStart.Asked => true,
            SceneStart.PickedUp => actionType == AutomationActionTypes.DmxSceneControl && !runsForSetTime,
            _ => !ProjectionProgramRunnerService.RepeatsScene(previous, scene),
        };
    }

    /// <summary>
    /// Whether a screen may drive a kiosk. Shows belong to the whole company, so without this a show
    /// playing at one location could change the lights at another. A kiosk with no location set isn't
    /// limited, or cues would do nothing until every kiosk had one.
    /// </summary>
    public static bool CanReach(Guid screenKiosk, int? screenLocation, Guid targetKiosk, int? targetLocation) =>
        screenKiosk == targetKiosk || screenLocation is null || targetLocation is null || screenLocation == targetLocation;
}
