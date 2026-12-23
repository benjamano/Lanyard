using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;

namespace Lanyard.App.Components.Shows;

/// <summary>A ready-made show to start from.</summary>
public sealed record ShowTemplate(string Key, string Name, string Description, Func<List<ShowScene>> Scenes);

/// <summary>
/// The starting points New show offers. Each builds fresh scenes (new ids) using live data where it
/// helps, with fallbacks that read well on a screen with no data yet. Every one must save as it
/// stands (a test checks), so nothing here needs a file, kiosk or dashboard chosen first.
/// </summary>
public static class ShowTemplates
{
    public static IReadOnlyList<ShowTemplate> All { get; } =
    [
        new("blank", "Blank", "One scene with a title to type over.", () => [ShowDraft.NewScene()]),

        new("leaderboard", "Leaderboard loop", "Today's top score, the last winner, and the time and opening hours.", () =>
        [
            Scene("Champions", SceneLayout.LowerThird, "#1b2a4a", SceneTransition.Fade, 10,
                Title(0, "Today's champions", "Can you beat them?"),
                Text(1, "{game.top-score-today|Be the first on the board!}")),
            Scene("Last winner", SceneLayout.Full, "#0f3d2e", SceneTransition.Slide, 8,
                Title(0, "Last game: {game.last-winner|who will win next?}", "Next game starting soon")),
            Scene("Time and hours", SceneLayout.SplitLeftRight, "#202733", SceneTransition.Fade, 8,
                Layer(0, SceneLayerKind.Clock, new ClockLayerSettings { Label = "The time now" }),
                Title(1, "Open today", "{location.opening-hours-today|Ask at the desk}")),
        ]),

        new("party", "Party welcome", "A birthday welcome with the child's name and what's coming up next.", () =>
        [
            Scene("Welcome", SceneLayout.Full, "#5a1f4a", SceneTransition.Zoom, 12,
                Title(0, "{party.welcome|Welcome to the party!}", "{party.next-up|Have a brilliant time}")),
            Scene("Birthday star", SceneLayout.LowerThird, "#1b2a4a", SceneTransition.Fade, 10,
                Layer(0, SceneLayerKind.Text, new TextLayerSettings { Text = "Happy birthday {party.child-name|superstar}!", Colour = "#ffd166" }),
                Text(1, "{party.next-up|Food and games coming up}")),
        ]),

        new("game", "Game in progress", "Time left and who's leading in the laser game, with the clock.", () =>
        [
            Scene("Time left", SceneLayout.Full, "#202733", SceneTransition.Cut, 6,
                Title(0, "{game.live-time-left|Get ready!}", "Time left in this game")),
            Scene("Leading", SceneLayout.SplitLeftRight, "#3a1414", SceneTransition.Slide, 6,
                Title(0, "In the lead", "{game.live-leading-team|It's anyone's game}"),
                Layer(1, SceneLayerKind.Clock, new ClockLayerSettings())),
        ]),

        new("opening", "Opening hours and things to do", "Today's hours, a countdown to opening, and what's on offer.", () =>
        [
            Scene("Hours", SceneLayout.Full, "#1b2a4a", SceneTransition.Fade, 10,
                Title(0, "Open today", "{location.opening-hours-today|Ask at the desk for today's hours}")),
            Scene("Doors open", SceneLayout.Full, "#0f3d2e", SceneTransition.Fade, 10,
                Layer(0, SceneLayerKind.Countdown, new CountdownLayerSettings { Target = new TimeOnly(10, 0), Label = "Doors open in", DoneText = "We're open: come on in!" })),
            Scene("Things to do", SceneLayout.Grid2x2, "#202733", SceneTransition.Zoom, 10,
                Title(0, "Laser tag", "Games every 20 minutes"),
                Title(1, "Soft play", "Under 5s welcome"),
                Title(2, "Parties", "Ask about booking"),
                Title(3, "Café", "Hot food and drinks")),
        ]),
    ];

    public static ShowTemplate? Find(string? key) => All.FirstOrDefault(t => t.Key == key);

    private static ShowScene Scene(string name, SceneLayout layout, string colour, SceneTransition transition, int seconds, params ShowSceneLayer[] layers) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        Layout = layout,
        BackgroundKind = SceneBackgroundKind.Colour,
        BackgroundColour = colour,
        Transition = transition,
        TransitionMilliseconds = 600,
        AdvanceKind = SceneAdvanceKind.AfterTime,
        DurationMilliseconds = seconds * 1000,
        IsActive = true,
        Layers = [.. layers],
    };

    private static ShowSceneLayer Title(int slot, string title, string subtitle) =>
        Layer(slot, SceneLayerKind.Title, new TitleLayerSettings { Title = title, Subtitle = subtitle });

    private static ShowSceneLayer Text(int slot, string text) =>
        Layer(slot, SceneLayerKind.Text, new TextLayerSettings { Text = text });

    private static ShowSceneLayer Layer<T>(int slot, SceneLayerKind kind, T settings) => new()
    {
        Id = Guid.NewGuid(),
        Slot = slot,
        Kind = kind,
        IsActive = true,
        SettingsJson = SceneLayerSettingsJson.Serialize(settings),
    };
}
