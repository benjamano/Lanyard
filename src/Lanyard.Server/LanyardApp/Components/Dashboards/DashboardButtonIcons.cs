using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.FluentUI.AspNetCore.Components;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;

namespace Lanyard.App.Components.Dashboards;

// The icons a dashboard button can show. ButtonWidget.Icon stores the Key, so keys must never be
// renamed or reused once shipped - a removed key just renders the button without an icon.
public static class DashboardButtonIcons
{
    public sealed record ButtonIcon(string Key, string Label, Func<Icon> Create);

    public static readonly IReadOnlyList<ButtonIcon> All =
    [
        new("play", "Play", () => new Icons.Regular.Size24.Play()),
        new("pause", "Pause", () => new Icons.Regular.Size24.Pause()),
        new("stop", "Stop", () => new Icons.Regular.Size24.Stop()),
        new("next", "Next", () => new Icons.Regular.Size24.Next()),
        new("previous", "Previous", () => new Icons.Regular.Size24.Previous()),
        new("replay", "Replay", () => new Icons.Regular.Size24.ArrowCounterclockwise()),
        new("video", "Video", () => new Icons.Regular.Size24.Video()),
        new("projector", "Screen", () => new Icons.Regular.Size24.Desktop()),
        new("slideshow", "Slideshow", () => new Icons.Regular.Size24.SlideMultiple()),
        new("image", "Image", () => new Icons.Regular.Size24.Image()),
        new("megaphone", "Briefing", () => new Icons.Regular.Size24.Megaphone()),
        new("speaker", "Sound", () => new Icons.Regular.Size24.Speaker2()),
        new("music", "Music", () => new Icons.Regular.Size24.MusicNote2()),
        new("mic", "Microphone", () => new Icons.Regular.Size24.Mic()),
        new("lightbulb", "Lights", () => new Icons.Regular.Size24.Lightbulb()),
        new("flash", "Flash", () => new Icons.Regular.Size24.Flash()),
        new("target", "Target", () => new Icons.Regular.Size24.Target()),
        new("trophy", "Trophy", () => new Icons.Regular.Size24.Trophy()),
        new("games", "Game", () => new Icons.Regular.Size24.Games()),
        new("timer", "Timer", () => new Icons.Regular.Size24.Timer()),
        new("clock", "Clock", () => new Icons.Regular.Size24.Clock()),
        new("people", "People", () => new Icons.Regular.Size24.People()),
        new("party", "Party", () => new Icons.Regular.Size24.Balloon()),
        new("food", "Food", () => new Icons.Regular.Size24.Food()),
        new("star", "Star", () => new Icons.Regular.Size24.Star()),
        new("heart", "Heart", () => new Icons.Regular.Size24.Heart()),
        new("warning", "Warning", () => new Icons.Regular.Size24.Warning()),
        new("info", "Info", () => new Icons.Regular.Size24.Info()),
        new("checkmark", "Done", () => new Icons.Regular.Size24.CheckmarkCircle()),
        new("power", "Power", () => new Icons.Regular.Size24.Power()),
        new("home", "Home", () => new Icons.Regular.Size24.Home()),
        new("door", "Door", () => new Icons.Regular.Size24.Door())
    ];

    private static readonly Dictionary<string, ButtonIcon> ByKey = All.ToDictionary(i => i.Key);

    public static ButtonIcon? Find(string? key) =>
        key is not null && ByKey.TryGetValue(key, out ButtonIcon? icon) ? icon : null;

    // ButtonWidget.Icon when somebody chose to have no icon. Null means nobody has chosen.
    public const string None = "none";

    // The icon the button shows. A labelled button that starts something gets one until somebody chooses.
    public static ButtonIcon? For(ButtonWidget widget) => Find(widget.Icon ?? (string.IsNullOrWhiteSpace(widget.Label) ? null : widget.ActionType switch
    {
        ButtonActionType.TriggerProjectionProgram or ButtonActionType.RunAutomationRule => "play",
        ButtonActionType.RunLightingScene => "lightbulb",
        _ => null
    }));
}
