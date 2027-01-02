using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;

namespace Lanyard.Application.Services;

public static class LaserGamesOn
{
    // The end of a game isn't seen when its box is switched off part-way, so none counts for longer than this.
    private static readonly TimeSpan LongestGame = TimeSpan.FromHours(2);

    /// <summary>Whether this kiosk's laser box has a real game on, or about to start.</summary>
    public static bool IsPlaying(this ILaserGameStatusStore games, Guid clientId, DateTime nowUtc) =>
        games.TryGetStatus(clientId, out LaserGameStatusDTO? status)
        && status is { Status: GameStatus.InGame or GameStatus.GetReady, IsReplay: false }
        && nowUtc - (games.TryGetGameStart(clientId, out DateTime started) ? started : status.LastUpdateUtc) <= LongestGame;

    /// <summary>Every kiosk <see cref="IsPlaying"/> is true of.</summary>
    public static List<Guid> Playing(this ILaserGameStatusStore games, DateTime nowUtc) =>
        [.. games.GetAllStatuses().Keys.Where(x => games.IsPlaying(x, nowUtc))];
}
