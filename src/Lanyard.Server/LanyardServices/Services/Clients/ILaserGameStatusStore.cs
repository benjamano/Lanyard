using Lanyard.Shared.DTO;

namespace Lanyard.Application.Services;

/// <summary>A saved game, with the scores last saved to it so a repeat of them is recognised.</summary>
public sealed record SavedLaserGame(Guid GameResultId, IReadOnlyList<PlayerScoreDTO> Scores);

public interface ILaserGameStatusStore
{
    void UpdateStatus(Guid clientId, LaserGameStatusDTO status);
    bool TryGetStatus(Guid clientId, out LaserGameStatusDTO? status);
    IReadOnlyDictionary<Guid, LaserGameStatusDTO> GetAllStatuses();

    // The time left, counted down smoothly between the box's reports, for a clock somebody watches.
    // Rules, shows and announcements use the status's own TimeRemainingSeconds, which is what the box
    // said, up to about 5 seconds ago. 0 for a kiosk that hasn't reported a game.
    int GetSecondsLeft(Guid clientId);
    void RemoveStatus(Guid clientId);

    // The hub marks when it sees a kiosk's game go InGame, so the finished game can be saved with
    // its real start time. Kept here rather than on the DTO because every kiosk report replaces
    // the stored DTO wholesale.
    void MarkGameStarted(Guid clientId, DateTime startedAtUtc);
    bool TryGetGameStart(Guid clientId, out DateTime startedAtUtc);

    // Called once a game's end has been handled, so the next game can never pick up this one's
    // start (for example if the server misses the edge between two games).
    void ClearGameStart(Guid clientId);

    // The game last saved for a kiosk, until its next one starts. Outlives a disconnect, because the
    // scores still to come for it can arrive after the kiosk is back. Null means there isn't one.
    void SetLastSavedGame(Guid clientId, SavedLaserGame? game);
    SavedLaserGame? GetLastSavedGame(Guid clientId);

    // Raised once a finished game has been saved, and again each time late scores correct it, so history views can reload straight away
    // instead of polling. The status update for the end edge fires before the save completes, so
    // that event is too early to read the new row.
    void NotifyGameRecorded(Guid clientId);

    event Action<LaserGameStatusDTO>? OnStatusUpdated;
    event Action<Guid>? OnGameRecorded;

    // Raised when a kiosk's status is dropped because it disconnected, so a screen showing its game
    // can say the scores are out of date instead of counting down as if nothing had happened.
    event Action<Guid>? OnStatusRemoved;
}
