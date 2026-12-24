using System.Text.Json;
using Lanyard.Application.Services;
using Lanyard.Infrastructure.DTO.Dmx;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;

namespace Lanyard.App.Components.Automation;

// One action as the rule editors hold it: every type's fields at once, so switching type doesn't
// lose what was chosen. Used by the rule page and the classic rule window.
public sealed class AutomationActionRow
{
    // Tells rows apart on the page, saved or not.
    public Guid Key { get; } = Guid.NewGuid();

    public Guid? ExistingActionId { get; set; }
    public string ActionType { get; set; } = AutomationActionTypes.MusicControl;
    public string TargetClientIdString { get; set; } = string.Empty;
    public string Operation { get; set; } = "Play";
    public Guid? PlaylistId { get; set; }
    public bool ResumeIfLoaded { get; set; }
    // Empty = leave the kiosk's current setting alone.
    public string Shuffle { get; set; } = string.Empty;
    public string Repeat { get; set; } = string.Empty;
    public string ProjectionProgramIdString { get; set; } = string.Empty;
    public string ShowRepeat { get; set; } = nameof(ShowTriggerRepeat.AsScreenIsSetUp);
    public string ShowPriority { get; set; } = nameof(ShowTriggerPriority.Normal);
    public string DisplayIndexString { get; set; } = "default";
    public List<ClientAvailableScreen> Screens { get; set; } = [];
    public string DmxOperation { get; set; } = DmxSceneControlActionExecutor.StartScene;
    public string SceneIdString { get; set; } = string.Empty;
    public int? HoldMilliseconds { get; set; }

    // Stored in milliseconds, typed in seconds. Empty or zero means it runs until stopped.
    public double? HoldSeconds
    {
        get => HoldMilliseconds / 1000d;
        set => HoldMilliseconds = value is > 0 ? (int)Math.Min(Math.Round(value.Value * 1000), int.MaxValue) : null;
    }

    public List<DmxSceneDTO> Scenes { get; set; } = [];
    public string ProjectionControlOperation { get; set; } = ProjectionProgramControlActionExecutor.Start;
    public string AudioClipIdString { get; set; } = string.Empty;

    // What the action still needs, said under its own field once Save has been pressed.
    public string? KioskError => string.IsNullOrEmpty(TargetClientIdString) ? "Choose a kiosk." : null;

    // Only starting a show needs one picked: the other operations act on whatever is on the screen.
    public string? ShowError =>
        StartsAShow && string.IsNullOrEmpty(ProjectionProgramIdString) ? "Choose a show." : null;

    public string? SceneError =>
        ActionType == AutomationActionTypes.DmxSceneControl
            && DmxOperation != DmxSceneControlActionExecutor.StopAllScenes
            && string.IsNullOrEmpty(SceneIdString)
            ? "Choose a scene."
            : null;

    public string? ClipError =>
        ActionType == AutomationActionTypes.PlayAudioClip && !Guid.TryParse(AudioClipIdString, out _) ? "Choose an audio clip." : null;

    public string? FirstError => KioskError ?? ShowError ?? SceneError ?? ClipError;

    public bool IsValid => FirstError is null;

    private bool StartsAShow =>
        ActionType == AutomationActionTypes.StartProjectionProgram
        || (ActionType == AutomationActionTypes.ProjectionProgramControl && ProjectionControlOperation == ProjectionProgramControlActionExecutor.Start);

    // Show actions pick one of the kiosk's screens.
    public bool UsesScreens =>
        ActionType is AutomationActionTypes.StartProjectionProgram or AutomationActionTypes.StopProjectionProgram
            or AutomationActionTypes.ProjectionProgramControl;

    public bool UsesScenes => ActionType == AutomationActionTypes.DmxSceneControl;

    // An action whose stored settings can't be read comes back with none chosen, so the rule still
    // opens and the action can be filled in again or removed.
    public static AutomationActionRow From(AutomationRuleAction action)
    {
        try
        {
            return Read(action);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return new AutomationActionRow { ExistingActionId = action.Id, ActionType = action.ActionType };
        }
    }

    private static AutomationActionRow Read(AutomationRuleAction action)
    {
        using JsonDocument doc = JsonDocument.Parse(action.ParametersJson);
        JsonElement root = doc.RootElement;

        AutomationActionRow row = new()
        {
            ExistingActionId = action.Id,
            ActionType = action.ActionType
        };

        if (root.TryGetProperty("TargetClientId", out JsonElement targetClientElement) &&
            targetClientElement.ValueKind == JsonValueKind.String &&
            targetClientElement.TryGetGuid(out Guid targetId))
        {
            row.TargetClientIdString = targetId.ToString();
        }

        if (action.ActionType == AutomationActionTypes.StopProjectionProgram)
        {
            if (root.TryGetProperty("DisplayIndex", out JsonElement stopDisplayElement) &&
                stopDisplayElement.ValueKind == JsonValueKind.Number)
            {
                row.DisplayIndexString = stopDisplayElement.GetInt32().ToString();
            }
        }
        else if (action.ActionType == AutomationActionTypes.StartProjectionProgram)
        {
            if (root.TryGetProperty("ProjectionProgramId", out JsonElement programElement) &&
                programElement.ValueKind == JsonValueKind.String &&
                programElement.TryGetGuid(out Guid programId))
            {
                row.ProjectionProgramIdString = programId.ToString();
            }

            if (root.TryGetProperty("DisplayIndex", out JsonElement displayElement) &&
                displayElement.ValueKind == JsonValueKind.Number)
            {
                row.DisplayIndexString = displayElement.GetInt32().ToString();
            }

            if (root.TryGetProperty("Repeat", out JsonElement repeatElement) && repeatElement.ValueKind == JsonValueKind.Number)
            {
                row.ShowRepeat = ((ShowTriggerRepeat)repeatElement.GetInt32()).ToString();
            }

            if (root.TryGetProperty("Priority", out JsonElement priorityElement) && priorityElement.ValueKind == JsonValueKind.Number)
            {
                row.ShowPriority = ((ShowTriggerPriority)priorityElement.GetInt32()).ToString();
            }
        }
        else if (action.ActionType == AutomationActionTypes.DmxSceneControl)
        {
            if (root.TryGetProperty("Operation", out JsonElement dmxOperationElement))
            {
                row.DmxOperation = dmxOperationElement.GetString() ?? DmxSceneControlActionExecutor.StartScene;
            }

            if (root.TryGetProperty("SceneId", out JsonElement sceneElement) &&
                sceneElement.ValueKind == JsonValueKind.String &&
                sceneElement.TryGetGuid(out Guid sceneId))
            {
                row.SceneIdString = sceneId.ToString();
            }

            // Absent on rules authored before hold support, which means no hold.
            if (root.TryGetProperty("HoldMilliseconds", out JsonElement holdElement) &&
                holdElement.ValueKind == JsonValueKind.Number &&
                holdElement.TryGetInt32(out int holdMilliseconds))
            {
                row.HoldMilliseconds = holdMilliseconds;
            }
        }
        else if (action.ActionType == AutomationActionTypes.ProjectionProgramControl)
        {
            if (root.TryGetProperty("Operation", out JsonElement projectionOperationElement))
            {
                row.ProjectionControlOperation = projectionOperationElement.GetString() ?? ProjectionProgramControlActionExecutor.Start;
            }

            if (root.TryGetProperty("ProjectionProgramId", out JsonElement controlProgramElement) &&
                controlProgramElement.ValueKind == JsonValueKind.String &&
                controlProgramElement.TryGetGuid(out Guid controlProgramId))
            {
                row.ProjectionProgramIdString = controlProgramId.ToString();
            }

            if (root.TryGetProperty("DisplayIndex", out JsonElement controlDisplayElement) &&
                controlDisplayElement.ValueKind == JsonValueKind.Number)
            {
                row.DisplayIndexString = controlDisplayElement.GetInt32().ToString();
            }
        }
        else if (action.ActionType == AutomationActionTypes.PlayAudioClip)
        {
            if (root.TryGetProperty("AudioClipId", out JsonElement clipElement) &&
                clipElement.ValueKind == JsonValueKind.String &&
                clipElement.TryGetGuid(out Guid audioClipId))
            {
                row.AudioClipIdString = audioClipId.ToString();
            }
        }
        else if (action.ActionType == AutomationActionTypes.MusicControl)
        {
            if (root.TryGetProperty("Operation", out JsonElement operationElement))
            {
                row.Operation = operationElement.GetString() ?? "Play";
            }

            if (root.TryGetProperty("PlaylistId", out JsonElement playlistElement) &&
                playlistElement.ValueKind == JsonValueKind.String &&
                playlistElement.TryGetGuid(out Guid playlistId))
            {
                row.PlaylistId = playlistId;
            }

            if (root.TryGetProperty("ResumeIfLoaded", out JsonElement resumeElement) &&
                resumeElement.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                row.ResumeIfLoaded = resumeElement.GetBoolean();
            }

            if (root.TryGetProperty("Shuffle", out JsonElement shuffleElement) &&
                shuffleElement.ValueKind == JsonValueKind.String)
            {
                row.Shuffle = shuffleElement.GetString() ?? string.Empty;
            }

            if (root.TryGetProperty("Repeat", out JsonElement repeatElement) &&
                repeatElement.ValueKind == JsonValueKind.String)
            {
                row.Repeat = repeatElement.GetString() ?? string.Empty;
            }
        }

        return row;
    }

    // The stored shape for this action's type. Works on an unfinished row too (its kiosk, show or clip
    // is then empty), so the editor can describe it and notice changes; Save checks IsValid first.
    public string ToParametersJson()
    {
        Guid targetClientId = ParseId(TargetClientIdString);

        if (ActionType == AutomationActionTypes.StopProjectionProgram)
        {
            return JsonSerializer.Serialize(new
            {
                TargetClientId = targetClientId,
                DisplayIndex = int.TryParse(DisplayIndexString, out int stopDisplayIndex) ? stopDisplayIndex : (int?)null
            });
        }
        else if (ActionType == AutomationActionTypes.StartProjectionProgram)
        {
            return JsonSerializer.Serialize(new
            {
                TargetClientId = targetClientId,
                ProjectionProgramId = ParseId(ProjectionProgramIdString),
                DisplayIndex = int.TryParse(DisplayIndexString, out int displayIndex) ? displayIndex : (int?)null,
                Repeat = Enum.TryParse(ShowRepeat, out ShowTriggerRepeat repeat) ? repeat : ShowTriggerRepeat.AsScreenIsSetUp,
                Priority = Enum.TryParse(ShowPriority, out ShowTriggerPriority priority) ? priority : ShowTriggerPriority.Normal
            });
        }
        else if (ActionType == AutomationActionTypes.DmxSceneControl)
        {
            return JsonSerializer.Serialize(new
            {
                TargetClientId = targetClientId,
                Operation = DmxOperation,
                SceneId = Guid.TryParse(SceneIdString, out Guid sceneId) ? sceneId : (Guid?)null,
                HoldMilliseconds = DmxOperation == DmxSceneControlActionExecutor.StartScene && HoldMilliseconds > 0
                    ? HoldMilliseconds
                    : null
            });
        }
        else if (ActionType == AutomationActionTypes.ProjectionProgramControl)
        {
            return JsonSerializer.Serialize(new
            {
                TargetClientId = targetClientId,
                Operation = ProjectionControlOperation,
                ProjectionProgramId = ProjectionControlOperation == ProjectionProgramControlActionExecutor.Start
                    && Guid.TryParse(ProjectionProgramIdString, out Guid controlProgramId)
                    ? controlProgramId
                    : (Guid?)null,
                DisplayIndex = int.TryParse(DisplayIndexString, out int controlDisplayIndex) ? controlDisplayIndex : (int?)null
            });
        }
        else if (ActionType == AutomationActionTypes.PlayAudioClip)
        {
            return JsonSerializer.Serialize(new AudioClipActionExecutor.AudioClipActionParameters
            {
                TargetClientId = targetClientId,
                AudioClipId = Guid.TryParse(AudioClipIdString, out Guid audioClipId) ? audioClipId : Guid.Empty
            });
        }
        else
        {
            bool isPlay = Operation == "Play";
            return JsonSerializer.Serialize(new
            {
                TargetClientId = targetClientId,
                Operation = Operation,
                // Pause has no playlist; dropping a stale one keeps the step's summary honest.
                PlaylistId = isPlay ? PlaylistId : null,
                ResumeIfLoaded = isPlay && PlaylistId is not null && ResumeIfLoaded,
                Shuffle = isPlay && !string.IsNullOrEmpty(Shuffle) ? Shuffle : null,
                Repeat = isPlay && !string.IsNullOrEmpty(Repeat) ? Repeat : null
            });
        }
    }

    private static Guid ParseId(string value) => Guid.TryParse(value, out Guid id) ? id : Guid.Empty;
}
