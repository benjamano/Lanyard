using Lanyard.Application.Services;

namespace Lanyard.App.Components.Manager;

// Plain names for the stored action types, matching the rule dialog's Action type list. Only used
// when an action's full description isn't available (it has since been removed from its rule).
public static class AutomationActionNames
{
    public static string For(string? actionType) => actionType switch
    {
        AutomationActionTypes.MusicControl => "Music control",
        AutomationActionTypes.StartProjectionProgram => "Start show",
        AutomationActionTypes.StopProjectionProgram => "Stop show",
        AutomationActionTypes.DmxSceneControl => "DMX scene control",
        AutomationActionTypes.ProjectionProgramControl => "Show control",
        AutomationActionTypes.PlayAudioClip => "Play audio clip",
        _ => "Unknown action"
    };
}
