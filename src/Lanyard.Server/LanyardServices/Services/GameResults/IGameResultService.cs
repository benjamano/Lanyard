using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Shared.DTO;

namespace Lanyard.Application.Services;

public interface IGameResultService
{
    /// <summary>The most places any Hall of Fame list has. Asking for more returns this many.</summary>
    const int MaxHallOfFamePlaces = 20;

    /// <summary>
    /// Persists one finished game and its final per-gun scores.
    /// </summary>
    /// <remarks>
    /// Callers must only invoke this on the InGame -> NotStarted edge. The kiosk keeps
    /// re-publishing the final scores for the whole idle period afterwards (GameStateService only
    /// clears them on the next game start), so calling this on every NotStarted heartbeat would
    /// write a duplicate row each time.
    ///
    /// The game is stored under the client's company. If the client can't be found (or isn't
    /// visible to the caller's company) nothing is written and a failed result is returned.
    /// </remarks>
    // startedAtUtc is when the server saw the game go InGame; null if it missed the start. Returns the
    // saved game's id, or null when there was nothing to save.
    Task<Result<Guid?>> RecordCompletedGameAsync(Guid clientId, LaserGameStatusDTO status, DateTime? startedAtUtc = null);

    /// <summary>
    /// Corrects a game that has only just finished with scores that arrived after its end. Ok(false)
    /// when it finished too long ago, or nothing in it changes.
    /// </summary>
    /// <remarks>
    /// The game is saved at the moment it ends, and the control box can send a gun's last score just
    /// after that. A score going to zero is ignored: that is the box clearing itself, not a result.
    /// </remarks>
    Task<Result<bool>> UpdateLateScoresAsync(Guid gameResultId, LaserGameStatusDTO status);

    // The kiosk's most recent finished games, newest first, with each game's winner worked out.
    // companyId works as it does for the Hall of Fame queries below.
    Task<Result<IReadOnlyList<RecentGameDTO>>> GetRecentGamesAsync(Guid clientId, int take, int? companyId);

    /// <summary>
    /// Top scores, best accuracy and team totals for one widget, served from <see cref="IHallOfFameCache"/>
    /// and only recomputed after a game is recorded or corrected, a gun is renamed, a kiosk moves, or
    /// the period starts again (midnight in the UK, whatever the server's clock is set to).
    /// </summary>
    /// <remarks>
    /// Signed-in callers always get their own company's leaderboard; a companyId naming a
    /// different company returns empty. System callers (kiosk displays) must pass the dashboard's
    /// company; with none they get an uncached, every-company result.
    /// </remarks>
    Task<Result<HallOfFameSnapshotDTO>> GetHallOfFameAsync(HallOfFamePeriod period, int take, Guid? clientId, int? companyId);

    // companyId limits results to one company's games. Kiosk displays run unfiltered (system
    // tenant), so they must pass the dashboard's company or they would see every company's games.
    // Null leaves it to the caller's own company. All three are parts of GetHallOfFameAsync's snapshot.
    Task<Result<IReadOnlyList<HallOfFameEntryDTO>>> GetTopScoresAsync(HallOfFamePeriod period, int take, Guid? clientId, int? companyId);

    Task<Result<IReadOnlyList<HallOfFameEntryDTO>>> GetTopAccuracyAsync(HallOfFamePeriod period, int take, Guid? clientId, int? companyId);

    Task<Result<IReadOnlyList<HallOfFameTeamTotalDTO>>> GetTopTeamTotalsAsync(HallOfFamePeriod period, Guid? clientId, int? companyId);
}
