using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;

namespace Lanyard.Application.Services;

/// <summary>
/// Owns the scene/timing loop for shows (projection programs), so the server - not a single
/// kiosk browser circuit - is the authority on what is playing where. Mirrors
/// <see cref="IDmxSceneRunnerService"/>; runs are keyed by (clientId, displayIndex)
/// because one client can project a different show on each display at once. "Step" in the
/// member names means a scene of the show's published revision.
/// </summary>
public interface IProjectionProgramRunnerService
{
    /// <summary>clientId, displayIndex, programId</summary>
    event Action<Guid, int, Guid>? OnProgramStarted;

    /// <summary>clientId, displayIndex, scene index (into <see cref="ProjectionRunState.Scenes"/>)</summary>
    event Action<Guid, int, int>? OnProgramStepAdvanced;

    /// <summary>clientId, displayIndex, isPaused</summary>
    event Action<Guid, int, bool>? OnProgramPauseChanged;

    /// <summary>clientId, displayIndex, programId</summary>
    event Action<Guid, int, Guid>? OnProgramStopped;

    /// <summary>
    /// clientId, displayIndex, programId - raised when a temporary (triggered) run finishes
    /// its configured repeats without being stopped, so the kiosk window can be closed and
    /// the client's ambient projection settings restored. Ambient runs have no window to
    /// close, so they only raise <see cref="OnProgramStopped"/>.
    /// </summary>
    event Action<Guid, int, Guid>? OnProgramCompletedNaturally;

    /// <summary>
    /// clientId, displayIndex, scene index - raised when a held scene's live data was re-resolved
    /// and at least one value changed. Read the new values from <see cref="ProjectionRunState.BoundValues"/>.
    /// </summary>
    event Action<Guid, int, int>? OnProgramStepValuesChanged;

    /// <summary>
    /// A scene came on screen, with what its cues need to know. Raised from the show's own loop, so
    /// a handler mustn't hold it up.
    /// </summary>
    event Action<ShowSceneShown>? OnSceneShown;

    /// <summary>The run with this id has finished, been stopped or been replaced. Always after its last <see cref="OnSceneShown"/>.</summary>
    event Action<Guid>? OnRunEnded;

    /// <summary>
    /// Starts a show's published revision on a client's display, replacing whatever it was
    /// playing. Fails if the show and the client belong to different companies, or the show has
    /// never been published. If the display is already playing this show in the same way
    /// (temporary or not), the caller joins that run instead, so a reloaded kiosk page carries on
    /// where the show was. Returns the run id: a page that calls this must call
    /// <see cref="Release"/> with it when it goes away.
    /// </summary>
    Task<Result<Guid>> StartAsync(Guid clientId, int displayIndex, Guid programId, bool repeatInfinitely, int repeatCount, bool isTemporaryTrigger);

    Result<bool> Pause(Guid clientId, int displayIndex);
    Result<bool> Resume(Guid clientId, int displayIndex);

    /// <summary>Jumps playback to <paramref name="stepIndex"/> in the run's snapshotted step list.</summary>
    Result<bool> SkipToStep(Guid clientId, int displayIndex, int stepIndex);

    Result<bool> SkipToNextStep(Guid clientId, int displayIndex);
    Result<bool> SkipToPreviousStep(Guid clientId, int displayIndex);

    /// <summary>
    /// Stops the run on a display. When <paramref name="runId"/> is supplied the call is a
    /// no-op unless it matches the run currently on that display.
    /// </summary>
    Result<bool> Stop(Guid clientId, int displayIndex, Guid? runId = null);

    /// <summary>
    /// A kiosk page that started (or joined) <paramref name="runId"/> has gone. When no page is
    /// left, the run keeps playing for a short grace period in case one comes back (a reload),
    /// then stops. A no-op if the display has moved on to another run.
    /// </summary>
    void Release(Guid clientId, int displayIndex, Guid runId);

    /// <summary>
    /// The kiosk page reports that the current scene's video has loaded, with its length in
    /// seconds (NaN, Infinity or negative when the browser can't tell), for a scene that moves on
    /// when its video ends. Fails unless <paramref name="runId"/> is the run on that display,
    /// <paramref name="stepSequence"/> is its current <see cref="ProjectionRunState.StepSequence"/>,
    /// and that scene waits for its video.
    /// </summary>
    Result<bool> ReportVideoLoaded(Guid clientId, int displayIndex, Guid runId, int stepSequence, double durationSeconds);

    /// <summary>
    /// The kiosk page reports that the current scene's video finished (or failed to play), so a
    /// scene that waits for its video moves on. Fails on the same terms as <see cref="ReportVideoLoaded"/>.
    /// </summary>
    Result<bool> ReportVideoEnded(Guid clientId, int displayIndex, Guid runId, int stepSequence);

    /// <summary>A display's schedule changed: its run reads it again at its next scene.</summary>
    void ChannelChanged(Guid clientId, int displayIndex);

    /// <summary>
    /// A trigger is about to make the kiosk open <paramref name="showId"/> on the display: when its
    /// page starts it, it repeats and holds the screen as asked here.
    /// </summary>
    /// <param name="playDraft">Play the show's unpublished draft rather than what's published (Preview on screen).</param>
    /// <param name="withCues">Set off its scenes' cues (lights, clips, music). Null means yes, except for a draft.</param>
    void ExpectTrigger(Guid clientId, int displayIndex, Guid showId, ShowTriggerRepeat repeat, ShowTriggerPriority priority, bool playDraft = false, bool? withCues = null);

    /// <summary>Fails when a triggered show of higher priority is playing on the display.</summary>
    Result<bool> CanTrigger(Guid clientId, int displayIndex, ShowTriggerPriority priority);

    ProjectionRunState? GetRunningState(Guid clientId, int displayIndex);

    List<ProjectionRunState> GetRunningStates();
}

/// <param name="RunId">One playing of a show on one screen.</param>
/// <param name="RunOrder">Counts up with each run started, so a late word from a replaced run can be told apart.</param>
/// <param name="Scenes">Every scene of the show, in order.</param>
/// <param name="SceneIndex">The one that came on, or -1 when none of them can show right now.</param>
/// <param name="Previous">The scene of this show that was on before it, if any.</param>
/// <param name="Before">For the first scene of a show carrying on after another cut into it: the scenes that had been on, latest first. Empty otherwise.</param>
/// <param name="WithCues">False for a show played without its lights and sound.</param>
public sealed record ShowSceneShown(
    Guid RunId,
    long RunOrder,
    Guid ClientId,
    int DisplayIndex,
    Guid ShowId,
    string ShowName,
    int CompanyId,
    int? LocationId,
    IReadOnlyList<ShowScene> Scenes,
    int SceneIndex,
    ShowScene? Previous,
    SceneStart Start,
    IReadOnlyList<int> Before,
    bool WithCues)
{
    public ShowScene? Scene => SceneIndex >= 0 && SceneIndex < Scenes.Count ? Scenes[SceneIndex] : null;
}
