using System.Globalization;
using Lanyard.Application.Services.Projection.Bindings;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection;
using Lanyard.Shared.Projection.Shows;

namespace Lanyard.Application.Services.Projection.Shows;

/// <summary>
/// Turns an old projection program's steps into show scenes that look and time the same on screen.
/// Pure: the caller loads the steps (with template, parameters and values) and saves the scenes.
/// </summary>
/// <remarks>
/// Delay and Wait for Game steps drew nothing, so the previous step stayed on screen while they
/// held. A Delay after a timed scene just lengthens it. Anything else that held (a Delay after a
/// wait, or any Wait for Game, which only starts watching once the previous step's time is up)
/// becomes a copy of the previous scene with a cut transition, so the screen doesn't change.
/// </remarks>
public static class ShowStepConverter
{
    public static List<ShowScene> Convert(IEnumerable<ProjectionProgramStep> steps)
    {
        List<ShowScene> scenes = [];

        // A step whose template is gone was skipped by the old runner, so it leaves no gap here.
        foreach (ProjectionProgramStep step in steps.Where(s => s.IsActive && s.Template is not null).OrderBy(s => s.SortOrder))
        {
            int hold = (int)ProjectionSequence.EffectiveHold(step.HoldForMilliseconds).TotalMilliseconds;
            string? templateName = step.Template?.Name;
            ShowScene? previous = scenes.LastOrDefault();

            switch (templateName)
            {
                case ProjectionTemplateNames.ShowText:
                    scenes.Add(Scene(hold, "Text", SceneLayerKind.Text, SceneLayerSettingsJson.Serialize(new TextLayerSettings { Text = TextFor(step) })));
                    break;

                case ProjectionTemplateNames.PlayVideo:
                    scenes.Add(VideoScene(step, hold));
                    break;

                case ProjectionTemplateNames.Dashboard:
                    scenes.Add(Scene(hold, "Dashboard", SceneLayerKind.Dashboard, SceneLayerSettingsJson.Serialize(new DashboardLayerSettings
                    {
                        DashboardId = Guid.TryParse(Value(step, ProjectionParameterNames.Dashboard), out Guid dashboardId) ? dashboardId : null,
                    })));
                    break;

                case ProjectionTemplateNames.LiveCapture:
                    scenes.Add(Scene(hold, "Live camera", SceneLayerKind.Camera, SceneLayerSettingsJson.Serialize(new CameraLayerSettings
                    {
                        VideoDevice = NullIfBlank(Value(step, ProjectionParameterNames.VideoDevice)),
                        EnableAudio = bool.TryParse(Value(step, ProjectionParameterNames.EnableAudio), out bool audio) && audio,
                    })));
                    break;

                case ProjectionTemplateNames.Delay when previous is { AdvanceKind: SceneAdvanceKind.AfterTime }:
                    previous.DurationMilliseconds += hold;
                    break;

                case ProjectionTemplateNames.Delay:
                    scenes.Add(Continuation(previous, hold, SceneAdvanceKind.AfterTime, null));
                    break;

                case GameWaitStepNames.Template:
                    Result<GameWaitSettings> wait = GameWaitSettings.Parse(ValuesByName(step));

                    // A wait that doesn't parse stopped the old program starting at all; holding
                    // for the step's time is the closest working thing.
                    scenes.Add(wait.IsSuccess
                        ? Continuation(previous, hold, SceneAdvanceKind.GameEvent, wait.Data!.ToJson())
                        : Continuation(previous, hold, SceneAdvanceKind.AfterTime, null));
                    break;

                default:
                    // An unknown template drew nothing, leaving a blank screen for its hold.
                    scenes.Add(Blank(hold));
                    break;
            }
        }

        for (int i = 0; i < scenes.Count; i++)
        {
            scenes[i].SortOrder = i;
        }

        return scenes;
    }

    private static ShowScene VideoScene(ProjectionProgramStep step, int hold)
    {
        bool waitsForEnd = VideoEndWait.WaitsForVideoEnd(step);
        string? volumeText = Value(step, ProjectionParameterNames.Volume);

        return new ShowScene
        {
            Id = Guid.NewGuid(),
            Name = "Video",
            Layout = SceneLayout.Full,
            BackgroundKind = SceneBackgroundKind.Video,
            BackgroundFileId = Guid.TryParse(Value(step, ProjectionParameterNames.Video), out Guid fileId) ? fileId : null,
            BackgroundVolume = VolumePercent(volumeText),
            BackgroundLoop = !waitsForEnd && bool.TryParse(Value(step, ProjectionParameterNames.ShouldRepeat), out bool repeat) && repeat,
            Transition = SceneTransition.Cut,
            AdvanceKind = waitsForEnd ? SceneAdvanceKind.VideoEnds : SceneAdvanceKind.AfterTime,
            DurationMilliseconds = hold,
        };
    }

    /// <summary>
    /// The old video step's volume, read the way its kiosk page read it: a blank value played at
    /// 1 (of 100), and anything unreadable at full volume. Kept as it was so a converted show
    /// sounds the same; the editor shows the number so it can be changed.
    /// </summary>
    public static int VolumePercent(string? volumeText)
    {
        string text = string.IsNullOrWhiteSpace(volumeText) ? "1" : volumeText;

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            ? (int)Math.Round(Math.Clamp(value, 0, 100))
            : 100;
    }

    private static string TextFor(ProjectionProgramStep step)
    {
        ProjectionProgramParameterValue? value = step.ParameterValues
            .FirstOrDefault(v => v.Parameter is { IsActive: true } p && p.Name == ProjectionParameterNames.Text);

        if (value?.BindingKey is { Length: > 0 } key)
        {
            return ShowTokens.Token(key, ProjectionBindingCatalogue.FallbackFor(key, value.Value));
        }

        return value?.Value ?? string.Empty;
    }

    private static ShowScene Scene(int hold, string name, SceneLayerKind kind, string settingsJson) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        Layout = SceneLayout.Full,
        BackgroundKind = SceneBackgroundKind.None,
        Transition = SceneTransition.Cut,
        AdvanceKind = SceneAdvanceKind.AfterTime,
        DurationMilliseconds = hold,
        Layers = [new ShowSceneLayer { Id = Guid.NewGuid(), Slot = 0, Kind = kind, SettingsJson = settingsJson }],
    };

    private static ShowScene Blank(int hold) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Blank",
        Layout = SceneLayout.Full,
        BackgroundKind = SceneBackgroundKind.None,
        Transition = SceneTransition.Cut,
        AdvanceKind = SceneAdvanceKind.AfterTime,
        DurationMilliseconds = hold,
    };

    /// <summary>The previous scene again (so the screen doesn't change), held a different way.</summary>
    private static ShowScene Continuation(ShowScene? previous, int hold, SceneAdvanceKind advance, string? advanceSettingsJson)
    {
        ShowScene scene = previous is null ? Blank(hold) : new ShowScene
        {
            Id = Guid.NewGuid(),
            Name = previous.Name,
            Layout = previous.Layout,
            BackgroundKind = previous.BackgroundKind,
            BackgroundColour = previous.BackgroundColour,
            BackgroundFileId = previous.BackgroundFileId,
            BackgroundVolume = previous.BackgroundVolume,
            BackgroundLoop = previous.BackgroundLoop,
            ConditionsJson = previous.ConditionsJson,
            DurationMilliseconds = hold,
            Layers = previous.Layers
                .Select(l => new ShowSceneLayer { Id = Guid.NewGuid(), Slot = l.Slot, Kind = l.Kind, SettingsJson = l.SettingsJson, IsActive = l.IsActive })
                .ToList(),
        };

        string name = advance == SceneAdvanceKind.GameEvent ? $"{scene.Name} (wait for game)" : $"{scene.Name} (hold)";
        scene.Name = name.Length > 100 ? name[..100] : name;
        scene.Transition = SceneTransition.Cut;

        // The old screen just stayed as it was: a video carried on (or stayed on its last frame)
        // rather than starting again.
        scene.ContinuePreviousBackground = previous is { BackgroundKind: SceneBackgroundKind.Video };
        scene.AdvanceKind = advance;
        scene.AdvanceSettingsJson = advanceSettingsJson;

        return scene;
    }

    private static Dictionary<string, string?> ValuesByName(ProjectionProgramStep step) =>
        step.ParameterValues
            .Where(v => v.Parameter is { IsActive: true })
            .GroupBy(v => v.Parameter!.Name)
            .ToDictionary(g => g.Key, g => g.First().Value);

    private static string? Value(ProjectionProgramStep step, string parameterName) =>
        step.ParameterValues
            .FirstOrDefault(v => v.Parameter is { IsActive: true } p && p.Name == parameterName)
            ?.Value;

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
