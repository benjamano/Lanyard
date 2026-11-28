using System.Collections.Concurrent;
using Lanyard.Shared.DTO;

namespace Lanyard.Application.Services;

/// <summary>
/// In-memory state for recording and replaying laser games, per kiosk: one command at a time,
/// each kiosk's last reported state, and the replay sessions that decide whether a replay may
/// fire automation. Nothing here survives a restart, which only ever makes a replay quieter.
/// </summary>
public interface IPacketCaptureStore
{
    /// <summary>One command per kiosk at a time. False with the reason when one is already running.</summary>
    bool TryBegin(Guid clientId, out string? reason);
    void End(Guid clientId);

    void SaveState(Guid clientId, PacketCaptureStateDTO state);
    PacketCaptureStateDTO? GetState(Guid clientId);

    /// <summary>Raised with the kiosk's id whenever its state is saved, for live pages.</summary>
    event Action<Guid>? StateChanged;

    /// <summary>
    /// Starts (or replaces) a replay session. With a tag, the replay's statuses reach the
    /// automation engine as test runs; without one, they never reach it.
    /// </summary>
    void StartReplaySession(Guid clientId, AutomationRunTag? automation);
    void EndReplaySession(Guid clientId);

    /// <summary>The tag a replay's automation runs under, or null when it mustn't fire automation.</summary>
    AutomationRunTag? GetReplayAutomation(Guid clientId);

    /// <summary>Notes that the engine has been fed this kiosk's replay statuses under this tag.</summary>
    void NoteEngineFollowedReplay(Guid clientId, AutomationRunTag tag);

    /// <summary>
    /// When the kiosk goes back to live: the tag the engine followed the replay under, so the
    /// handover reaches it too and its edges line up again; null when it never saw the replay.
    /// </summary>
    AutomationRunTag? TakeEngineReplayTag(Guid clientId);

    void RememberRecordingRequester(Guid clientId, string userId);

    /// <summary>Who pressed Record on this kiosk, once; null when the server doesn't know.</summary>
    string? TakeRecordingRequester(Guid clientId);
}

public sealed class PacketCaptureStore(TimeProvider timeProvider) : IPacketCaptureStore
{
    // A replay is minutes long; anything older was abandoned (the kiosk went away mid-replay).
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(6);

    private readonly ConcurrentDictionary<Guid, byte> _busy = new();
    private readonly ConcurrentDictionary<Guid, PacketCaptureStateDTO> _states = new();
    private readonly ConcurrentDictionary<Guid, (AutomationRunTag? Tag, DateTime StartedUtc)> _sessions = new();
    private readonly ConcurrentDictionary<Guid, AutomationRunTag> _engineFollowed = new();
    private readonly ConcurrentDictionary<Guid, string> _requesters = new();

    public event Action<Guid>? StateChanged;

    public bool TryBegin(Guid clientId, out string? reason)
    {
        if (_busy.TryAdd(clientId, 0))
        {
            reason = null;
            return true;
        }

        reason = "This kiosk is already dealing with a recording or replay request. Try again in a moment.";
        return false;
    }

    public void End(Guid clientId) => _busy.TryRemove(clientId, out _);

    public void SaveState(Guid clientId, PacketCaptureStateDTO state)
    {
        _states[clientId] = state;
        StateChanged?.Invoke(clientId);
    }

    public PacketCaptureStateDTO? GetState(Guid clientId) => _states.TryGetValue(clientId, out PacketCaptureStateDTO? state) ? state : null;

    public void StartReplaySession(Guid clientId, AutomationRunTag? automation)
        => _sessions[clientId] = (automation, timeProvider.GetUtcNow().UtcDateTime);

    public void EndReplaySession(Guid clientId) => _sessions.TryRemove(clientId, out _);

    public AutomationRunTag? GetReplayAutomation(Guid clientId)
    {
        if (!_sessions.TryGetValue(clientId, out (AutomationRunTag? Tag, DateTime StartedUtc) session))
        {
            return null;
        }

        if (timeProvider.GetUtcNow().UtcDateTime - session.StartedUtc > SessionLifetime)
        {
            _sessions.TryRemove(clientId, out _);
            return null;
        }

        return session.Tag;
    }

    public void NoteEngineFollowedReplay(Guid clientId, AutomationRunTag tag) => _engineFollowed[clientId] = tag;

    public AutomationRunTag? TakeEngineReplayTag(Guid clientId) => _engineFollowed.TryRemove(clientId, out AutomationRunTag? tag) ? tag : null;

    public void RememberRecordingRequester(Guid clientId, string userId) => _requesters[clientId] = userId;

    public string? TakeRecordingRequester(Guid clientId) => _requesters.TryRemove(clientId, out string? userId) ? userId : null;
}
