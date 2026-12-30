using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Application.Services;

/// <summary>
/// Follows the kiosks a dashboard's "Show only when…" conditions name, and says when one of them has
/// started or stopped being in a game. A kiosk in a game reports several times a second, and nothing
/// else in those reports can show or hide a widget.
/// </summary>
/// <remarks>
/// Reports arrive on the hub's threads while the dashboard follows new widgets on its own. The store
/// is read inside the lock, so when two reports cross, the last one through sees the newest status.
/// </remarks>
public sealed class WidgetGameWatch(ILaserGameStatusStore gameStatus)
{
    private readonly Lock _lock = new();

    // Null until first asked about, which counts as a change: the game may have started or ended
    // after the dashboard was drawn.
    private Dictionary<Guid, bool?> _inGame = [];

    /// <summary>Follows the kiosks these widgets' conditions name, and only those.</summary>
    public void Follow(IEnumerable<DashboardWidget> widgets)
    {
        HashSet<Guid> kiosks = [.. widgets
            .SelectMany(w => WidgetShowConditions.Parse(w.ShowConditionsJson))
            .Select(WidgetVisibility.GameKioskId)
            .OfType<Guid>()];

        lock (_lock)
        {
            _inGame = kiosks.ToDictionary(id => id, id => _inGame.GetValueOrDefault(id));
        }
    }

    /// <summary>Whether this kiosk's game has started or ended since the last time it was asked about.</summary>
    public bool HasFlipped(Guid clientId)
    {
        lock (_lock)
        {
            return _inGame.ContainsKey(clientId) && Flipped(clientId);
        }
    }

    /// <summary>The same for all of them, for a dashboard that wasn't listening until now.</summary>
    public bool AnyFlipped()
    {
        lock (_lock)
        {
            // Count, not Any: each one has to be asked.
            return _inGame.Keys.ToList().Count(Flipped) > 0;
        }
    }

    private bool Flipped(Guid clientId)
    {
        bool? before = _inGame[clientId];
        bool now = WidgetVisibility.IsInGame(gameStatus, clientId);
        _inGame[clientId] = now;

        return before != now;
    }
}
