using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Infrastructure.DTO;

/// <summary>
/// A point-in-time snapshot of one projection program run, keyed by the
/// (ClientId, DisplayIndex) pair the runner uses - the same client can run a
/// different program on each of its physical displays at the same time.
/// </summary>
public class ProjectionRunState
{
    public required Guid RunId { get; init; }

    public required Guid ClientId { get; init; }
    public required int DisplayIndex { get; init; }

    public required Guid ProgramId { get; init; }
    public required string ProgramName { get; init; }

    /// <summary>
    /// The show's published scenes as loaded when the run started (or when a newer publish was
    /// picked up at a scene boundary), in play order. Kiosk pages render against this rather than
    /// re-reading the database, so an index reported by <c>OnProgramStepAdvanced</c> always
    /// resolves to the scene the runner is holding.
    /// </summary>
    public required IReadOnlyList<ShowScene> Scenes { get; init; }

    /// <summary>The published revision <see cref="Scenes"/> came from.</summary>
    public int RevisionNumber { get; init; }

    /// <summary>The scene on screen, as an index into <see cref="Scenes"/>.</summary>
    public required int CurrentStepIndex { get; init; }

    /// <summary>
    /// The scene expected after the current one (for preloading its media), or null when the show
    /// ends after it. A skip or a publish can still change what actually comes next.
    /// </summary>
    public int? NextStepIndex { get; init; }

    /// <summary>
    /// Goes up by one every time the runner announces a scene, including the same scene again on
    /// the next pass of a repeating show, so a page can tell a new pass from a repaint.
    /// </summary>
    public int StepSequence { get; init; }

    /// <summary>
    /// How long the current scene has played (paused time doesn't count), so a page that opens or
    /// reloads part-way through can pick its video up from there.
    /// </summary>
    public TimeSpan ScenePlayed { get; init; }

    /// <summary>
    /// True when the current scene was announced because someone skipped or jumped to it, so a
    /// page draws it afresh even if it's the scene already on screen. A scene that comes round
    /// again by itself (a one-scene show on repeat) is left as it is.
    /// </summary>
    public bool Redraw { get; init; }

    /// <summary>
    /// How long the current background video has played: longer than <see cref="ScenePlayed"/>
    /// when this scene carries on the previous scene's video.
    /// </summary>
    public TimeSpan BackgroundPlayed { get; init; }

    public ShowScene? CurrentScene => CurrentStepIndex >= 0 && CurrentStepIndex < Scenes.Count ? Scenes[CurrentStepIndex] : null;

    public required bool IsPaused { get; init; }

    public required bool IsTemporaryTrigger { get; init; }

    /// <summary>
    /// What each live-data token in the current scene's text shows right now, keyed by token key
    /// (such as <c>party.child-name</c>). A key with no data is left out, so the token's own
    /// fallback shows (see ShowTokens.Render).
    /// </summary>
    public IReadOnlyDictionary<string, string> BoundValues { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Set while the current scene waits for a game event: what it is waiting for and on which
    /// laser kiosk. Null for every other step.
    /// </summary>
    public ProjectionGameWaitState? GameWait { get; init; }
}

/// <summary>What a running "Wait for Game" step is waiting for.</summary>
public sealed record ProjectionGameWaitState(
    ProjectionGameEvent Event,
    Guid KioskClientId,
    string KioskName,
    int? SecondsLeft,
    int? GiveUpAfterMinutes);
