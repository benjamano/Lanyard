using Lanyard.Application.Services.LaserArena;
using Lanyard.Shared.DTO;
using System.Collections.Concurrent;

namespace Lanyard.Application.Services;

public class LaserGameStatusStore(TimeProvider? time = null) : ILaserGameStatusStore
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public event Action<LaserGameStatusDTO>? OnStatusUpdated;
    public event Action<Guid>? OnGameRecorded;
    public event Action<Guid>? OnStatusRemoved;

    private readonly ConcurrentDictionary<Guid, LaserGameStatusDTO> _statusByClientId = new();

    // Kept when a kiosk disconnects, so its game carries on from the right time when it's back.
    private readonly ConcurrentDictionary<Guid, LaserGameClock> _clockByClientId = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _gameStartedUtcByClientId = new();
    private readonly ConcurrentDictionary<Guid, SavedLaserGame> _lastSavedGameByClientId = new();

    public void UpdateStatus(Guid clientId, LaserGameStatusDTO status)
    {
        status.ClientId = clientId;
        LaserGameClock clock = _clockByClientId.GetOrAdd(clientId, _ => new LaserGameClock(ease: true));

        lock (clock)
        {
            status.LastUpdateUtc = _time.GetUtcNow().UtcDateTime;
            clock.Follow(status, status.LastUpdateUtc);
        }

        _statusByClientId.AddOrUpdate(clientId, status, (_, _) => status);

        OnStatusUpdated?.Invoke(status);
    }

    public bool TryGetStatus(Guid clientId, out LaserGameStatusDTO? status)
    {
        bool found = _statusByClientId.TryGetValue(clientId, out LaserGameStatusDTO? currentStatus);
        status = currentStatus;
        return found;
    }

    public int GetSecondsLeft(Guid clientId)
    {
        if (!_clockByClientId.TryGetValue(clientId, out LaserGameClock? clock))
        {
            return 0;
        }

        lock (clock)
        {
            return clock.Show(_time.GetUtcNow().UtcDateTime);
        }
    }

    public IReadOnlyDictionary<Guid, LaserGameStatusDTO> GetAllStatuses()
    {
        return _statusByClientId;
    }

    public void RemoveStatus(Guid clientId)
    {
        bool removed = _statusByClientId.TryRemove(clientId, out _);
        _gameStartedUtcByClientId.TryRemove(clientId, out _);

        if (removed)
        {
            OnStatusRemoved?.Invoke(clientId);
        }
    }

    public void MarkGameStarted(Guid clientId, DateTime startedAtUtc)
    {
        _gameStartedUtcByClientId[clientId] = startedAtUtc;
    }

    public bool TryGetGameStart(Guid clientId, out DateTime startedAtUtc)
    {
        return _gameStartedUtcByClientId.TryGetValue(clientId, out startedAtUtc);
    }

    public void ClearGameStart(Guid clientId)
    {
        _gameStartedUtcByClientId.TryRemove(clientId, out _);
    }

    public void SetLastSavedGame(Guid clientId, SavedLaserGame? game)
    {
        if (game is null)
        {
            _lastSavedGameByClientId.TryRemove(clientId, out _);
        }
        else
        {
            _lastSavedGameByClientId[clientId] = game;
        }
    }

    public SavedLaserGame? GetLastSavedGame(Guid clientId) => _lastSavedGameByClientId.GetValueOrDefault(clientId);

    public void NotifyGameRecorded(Guid clientId)
    {
        OnGameRecorded?.Invoke(clientId);
    }
}
