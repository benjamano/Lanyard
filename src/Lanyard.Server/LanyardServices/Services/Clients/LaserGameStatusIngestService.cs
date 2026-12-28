using Lanyard.Application.Services.Clients;
using Lanyard.Application.Services.LaserGuns;
using Lanyard.Infrastructure.DTO;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services;

public interface ILaserGameStatusIngestService
{
    /// <summary>Takes one laser game status publish from a kiosk the caller has already identified.</summary>
    Task IngestAsync(Guid clientId, LaserGameStatusDTO status);
}

/// <summary>
/// What happens when a kiosk publishes its laser game status: the live store (scoreboards and
/// widgets) always takes it, the automation engine takes it unless it is a replay nobody asked to
/// run automation for, and a finished real game is recorded. A replayed game is never recorded:
/// that would put made-up games in the Hall of Fame, the projection bindings and the insights.
/// </summary>
/// <remarks>
/// <see cref="LaserGameStatusDTO.IsReplay"/> comes from the kiosk, so it may only ever make the
/// server do less. Whether a replay fires automation is decided here, from the replay session an
/// Admin started (<see cref="IPacketCaptureStore"/>), never from anything the kiosk sends.
/// </remarks>
public sealed class LaserGameStatusIngestService(
    ILaserGameStatusStore statusStore,
    IAutomationEngineService automationEngine,
    IGameResultService gameResultService,
    IPacketCaptureStore captureStore,
    ILiveGunNames gunNames,
    IKioskEventLog kioskEvents,
    ILogger<LaserGameStatusIngestService> logger) : ILaserGameStatusIngestService
{
    public async Task IngestAsync(Guid clientId, LaserGameStatusDTO status)
    {
        await NameGunsAsync(clientId, status);

        // Read the previous status before overwriting it, so the InGame -> NotStarted edge can be
        // detected here. This has to be strictly edge-triggered: the kiosk goes on republishing
        // the finished game's scores for the whole idle period (GameStateService only clears them
        // on the next game start), so recording on any NotStarted heartbeat would write the same
        // game over and over.
        statusStore.TryGetStatus(clientId, out LaserGameStatusDTO? previous);

        bool gameJustEnded = previous?.Status == GameStatus.InGame && status.Status == GameStatus.NotStarted;

        // Also asked of the capture store: the live store forgets a kiosk when it disconnects, and
        // a kiosk that drops mid-replay must still come back through the handover.
        bool previousWasReplay = captureStore.SwapLastPublishWasReplay(clientId, status.IsReplay) || previous?.IsReplay == true;

        bool isRealGame = !status.IsReplay && !previousWasReplay;

        // Only a start the server actually saw is marked. With no previous status the server has
        // only just heard from this kiosk (a restart or reconnect) and the game may have been
        // running for a while; leaving it unmarked saves no start, and the history shows the
        // estimate (with its ≈) rather than a guess presented as exact. A replayed start is never
        // marked: it isn't a game anyone played.
        if (isRealGame && status.Status == GameStatus.InGame && previous is not null && previous.Status != GameStatus.InGame)
        {
            statusStore.MarkGameStarted(clientId, DateTime.UtcNow);
            kioskEvents.GameStarted(clientId);
        }

        statusStore.UpdateStatus(clientId, status);

        FeedAutomation(clientId, status, previousWasReplay);

        if (!gameJustEnded)
        {
            if (status.Status == GameStatus.InGame)
            {
                // Scores from here on belong to a new game, whatever becomes of it.
                statusStore.SetLastSavedGame(clientId, null);
            }
            else if (isRealGame && status.Status == GameStatus.NotStarted
                && statusStore.GetLastSavedGame(clientId) is SavedLaserGame game && ScoresChanged(game.Scores, status.PlayerScores))
            {
                await SaveLateScoresAsync(clientId, game, status);
            }

            return;
        }

        DateTime? startedAtUtc = statusStore.TryGetGameStart(clientId, out DateTime markedStartUtc) ? markedStartUtc : null;
        statusStore.ClearGameStart(clientId);

        // A replay ending, or a kiosk leaving a replay mid-game, is not a real game finishing.
        if (!isRealGame)
        {
            return;
        }

        kioskEvents.GameEnded(clientId, status.PlayerScores.Count);

        Result<Guid?> recordResult = await gameResultService.RecordCompletedGameAsync(clientId, status, startedAtUtc);

        if (!recordResult.IsSuccess)
        {
            logger.LogWarning("Failed to record completed game for client {ClientId}: {Error}", clientId, recordResult.Error);
        }
        else if (recordResult.Data is Guid gameResultId)
        {
            statusStore.SetLastSavedGame(clientId, new SavedLaserGame(gameResultId, status.PlayerScores));
            statusStore.NotifyGameRecorded(clientId);
        }
    }

    // The game was saved as it ended, so scores that change while the kiosk is idle are its last few
    // arriving. The service decides whether the game is recent enough for that to be so.
    private async Task SaveLateScoresAsync(Guid clientId, SavedLaserGame game, LaserGameStatusDTO status)
    {
        Result<bool> result = await gameResultService.UpdateLateScoresAsync(game.GameResultId, status);

        if (!result.IsSuccess)
        {
            // The game keeps its old scores in the store, so the kiosk's next report tries again.
            logger.LogWarning("Failed to save late scores for client {ClientId}: {Error}", clientId, result.Error);
            return;
        }

        statusStore.SetLastSavedGame(clientId, game with { Scores = status.PlayerScores });

        if (result.Data)
        {
            statusStore.NotifyGameRecorded(clientId);
        }
    }

    // The kiosk repeats its scores while idle, so this keeps the repeats away from the database.
    private static bool ScoresChanged(IReadOnlyList<PlayerScoreDTO> saved, IReadOnlyList<PlayerScoreDTO> now) =>
        now.Any(x => !saved.Any(y =>
            y.GunId == x.GunId && y.Score == x.Score && y.Accuracy == x.Accuracy && y.Team == x.Team));

    // Overwrites whatever the kiosk sent: the names on a public screen are the ones entered here.
    private async Task NameGunsAsync(Guid clientId, LaserGameStatusDTO status)
    {
        if (status.PlayerScores.Count == 0)
        {
            return;
        }

        GunNameLookup names = await gunNames.ForKioskAsync(clientId);

        foreach (PlayerScoreDTO score in status.PlayerScores)
        {
            score.GunName = names.NameOf(clientId, score.GunId);
        }
    }

    private void FeedAutomation(Guid clientId, LaserGameStatusDTO status, bool previousWasReplay)
    {
        AutomationRunTag? tag;

        if (status.IsReplay)
        {
            tag = captureStore.GetReplayAutomation(clientId);

            if (tag == null)
            {
                // No Admin asked for automation, so the engine never hears of the replay and its
                // idea of this kiosk stays where the real arena left it.
                return;
            }

            captureStore.NoteEngineFollowedReplay(clientId, tag);
        }
        else if (previousWasReplay)
        {
            // Back to live. If the engine followed the replay, it must be brought back in step
            // (still as the replay) before this real publish; if it never saw the replay, it
            // already is.
            AutomationRunTag? followed = captureStore.TakeEngineReplayTag(clientId);

            if (followed != null)
            {
                if (status.Status == GameStatus.NotStarted)
                {
                    // The kiosk dropped the replayed game: a handover, part of the replay.
                    tag = followed;
                }
                else
                {
                    // A real game started over the replay (the kiosk only leaves a replay mid-game
                    // when one does). Close the replayed game as the test it was, then let the
                    // real start through as itself.
                    automationEngine.EnqueueTransition(clientId, GameStatus.NotStarted, null, followed);
                    tag = null;
                }
            }
            else
            {
                tag = null;
            }
        }
        else
        {
            tag = null;
        }

        automationEngine.EnqueueTransition(clientId, status.Status, status, tag);

        // After EnqueueTransition, so a publish that starts a game is counted as that new game.
        automationEngine.EnqueueGameData(clientId, status, tag);
    }
}
