using Lanyard.Infrastructure.Models;

namespace Lanyard.Application.Services;

/// <summary>
/// The beat data for the song a kiosk has loaded. <see cref="Bpm"/> is null when it hasn't been
/// worked out (see <see cref="Status"/>); <see cref="FirstBeatOffsetSeconds"/> is null when only
/// the tempo is known (a BPM tag), so the rate is right but not where the beats fall.
/// </summary>
public sealed record SongBeatDetails(Guid SongId, double? Bpm, double? FirstBeatOffsetSeconds, BpmAnalysisStatus Status);

/// <summary>
/// Translates a client's current playback state into beat-grid delays for
/// BPM-synced DMX scene stepping.
/// </summary>
public interface IBeatClockService
{
    /// <summary>
    /// Delay until the next BPM-synced step boundary for this client, spanning
    /// <paramref name="beats"/> beats. Null when nothing is playing, the current
    /// song has no known BPM, or the inputs are invalid - callers fall back to
    /// the step's fixed Duration.
    /// </summary>
    Task<TimeSpan?> GetDelayUntilNextStepAsync(Guid clientId, double beats);

    /// <summary>
    /// The beat data for the song the kiosk has loaded, playing or not, or null when it has none.
    /// For a screen that shows the beat; the position comes from the now-playing snapshot.
    /// </summary>
    Task<SongBeatDetails?> GetBeatInfoAsync(Guid clientId);
}
