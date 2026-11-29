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
    /// The steps as snapshotted when the run started, in play order. Kiosk pages
    /// render against this rather than re-reading the database, so a step index
    /// reported by <c>OnProgramStepAdvanced</c> always resolves to the same step
    /// the runner is holding.
    /// </summary>
    public required IReadOnlyList<ProjectionProgramStep> Steps { get; init; }

    public required int CurrentStepIndex { get; init; }

    /// <summary>
    /// Goes up by one every time the runner announces a step, including the same step again on
    /// the next pass of a repeating program, so a page can tell a new pass from a repaint.
    /// </summary>
    public int StepSequence { get; init; }

    public required bool IsPaused { get; init; }

    public required bool IsTemporaryTrigger { get; init; }

    /// <summary>
    /// What the current step's data-bound parameters show right now, keyed by
    /// ProjectionProgramParameterValue.Id. Fixed values aren't in it - read those from the step.
    /// </summary>
    public IReadOnlyDictionary<Guid, string> BoundValues { get; init; } = new Dictionary<Guid, string>();

    /// <summary>
    /// Set while the current step is a "Wait for Game" step: what it is waiting for and on which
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
