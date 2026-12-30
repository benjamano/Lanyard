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

    /// <summary>Raised with the kiosk's id whenever its state is saved or cleared, for live pages.</summary>
    event Action<Guid>? StateChanged;

    /// <summary>Forgets a kiosk's state when it disconnects, so it doesn't look busy while it's gone.</summary>
    void ClearState(Guid clientId);

    /// <summary>Raised with the kiosk's id when one of its recordings has been stored, so open lists refresh.</summary>
    event Action<Guid>? RecordingSaved;

    void NotifyRecordingSaved(Guid clientId);

    /// <summary>
    /// Starts (or replaces) a replay session. With a tag, the replay's statuses reach the
    /// automation engine as test runs; without one, they never reach it.
    /// </summary>
    void StartReplaySession(Guid clientId, AutomationRunTag? automation);
    void EndReplaySession(Guid clientId);

    /// <summary>
    /// Follows the kiosk's reports: the session ends when the kiosk comes back to idle after
    /// reporting a replay under it. An idle report from before the replay began is ignored.
    /// </summary>
    void OnKioskReported(Guid clientId, PacketCaptureMode mode);

    /// <summary>The tag a replay's automation runs under, or null when it mustn't fire automation.</summary>
    AutomationRunTag? GetReplayAutomation(Guid clientId);

    /// <summary>Notes that the engine has been fed this kiosk's replay statuses under this tag.</summary>
    void NoteEngineFollowedReplay(Guid clientId, AutomationRunTag tag);

    /// <summary>
    /// When the kiosk goes back to live: the tag the engine followed the replay under, so the
    /// handover reaches it too and its edges line up again; null when it never saw the replay.
    /// </summary>
    AutomationRunTag? TakeEngineReplayTag(Guid clientId);

    /// <summary>
    /// Whether the kiosk's last laser game publish was a replay. Kept here as well as in the live
    /// status store, which is cleared when a kiosk disconnects, so a kiosk that drops mid-replay
    /// still comes back through the handover.
    /// </summary>
    bool SwapLastPublishWasReplay(Guid clientId, bool isReplay);

    void RememberRecordingRequester(Guid clientId, string userId, DateTime requestedUtc);

    /// <summary>
    /// Who pressed Record for a recording that started at this time, or null when the server
    /// doesn't know (it restarted, or the recording is older than the last Record pressed).
    /// </summary>
    string? FindRecordingRequester(Guid clientId, DateTime recordedAtUtc);

    /// <summary>Once that recording is safely stored, so a later one isn't credited to them too.</summary>
    void ForgetRecordingRequester(Guid clientId, string userId);
}

public sealed class PacketCaptureStore(TimeProvider timeProvider) : IPacketCaptureStore
{
    // A replay is minutes long; anything older was abandoned (the kiosk went away mid-replay).
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(6);

    // The kiosk stamps its recording a moment after the server sent Record; allow for clock drift.
    private static readonly TimeSpan RequesterClockSlack = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<Guid, byte> _busy = new();
    private readonly ConcurrentDictionary<Guid, PacketCaptureStateDTO> _states = new();
    private readonly ConcurrentDictionary<Guid, Session> _sessions = new();
    private readonly ConcurrentDictionary<Guid, AutomationRunTag> _engineFollowed = new();
    private readonly ConcurrentDictionary<Guid, bool> _lastPublishWasReplay = new();
    private readonly ConcurrentDictionary<Guid, (string UserId, DateTime RequestedUtc)> _requesters = new();

    public event Action<Guid>? StateChanged;
    public event Action<Guid>? RecordingSaved;

    public void ClearState(Guid clientId)
    {
        if (_states.TryRemove(clientId, out _))
        {
            StateChanged?.Invoke(clientId);
        }
    }

    public void NotifyRecordingSaved(Guid clientId) => RecordingSaved?.Invoke(clientId);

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
        => _sessions[clientId] = new Session(automation, timeProvider.GetUtcNow().UtcDateTime);

    public void EndReplaySession(Guid clientId) => _sessions.TryRemove(clientId, out _);

    public void OnKioskReported(Guid clientId, PacketCaptureMode mode)
    {
        if (!_sessions.TryGetValue(clientId, out Session? session))
        {
            return;
        }

        if (mode is PacketCaptureMode.Downloading or PacketCaptureMode.Replaying or PacketCaptureMode.ReplayFinished)
        {
            session.KioskReportedReplay = true;
        }
        else if (session.KioskReportedReplay)
        {
            _sessions.TryRemove(new KeyValuePair<Guid, Session>(clientId, session));
        }
    }

    public AutomationRunTag? GetReplayAutomation(Guid clientId)
    {
        if (!_sessions.TryGetValue(clientId, out Session? session))
        {
            return null;
        }

        if (timeProvider.GetUtcNow().UtcDateTime - session.StartedUtc > SessionLifetime)
        {
            _sessions.TryRemove(new KeyValuePair<Guid, Session>(clientId, session));
            return null;
        }

        return session.Tag;
    }

    public void NoteEngineFollowedReplay(Guid clientId, AutomationRunTag tag) => _engineFollowed[clientId] = tag;

    public AutomationRunTag? TakeEngineReplayTag(Guid clientId) => _engineFollowed.TryRemove(clientId, out AutomationRunTag? tag) ? tag : null;

    public bool SwapLastPublishWasReplay(Guid clientId, bool isReplay)
    {
        bool previous = false;

        _lastPublishWasReplay.AddOrUpdate(clientId, isReplay, (_, old) =>
        {
            previous = old;
            return isReplay;
        });

        return previous;
    }

    public void RememberRecordingRequester(Guid clientId, string userId, DateTime requestedUtc)
        => _requesters[clientId] = (userId, requestedUtc);

    public string? FindRecordingRequester(Guid clientId, DateTime recordedAtUtc)
        => _requesters.TryGetValue(clientId, out (string UserId, DateTime RequestedUtc) requester)
            && recordedAtUtc >= requester.RequestedUtc - RequesterClockSlack
                ? requester.UserId
                : null;

    public void ForgetRecordingRequester(Guid clientId, string userId)
    {
        if (_requesters.TryGetValue(clientId, out (string UserId, DateTime RequestedUtc) requester) && requester.UserId == userId)
        {
            _requesters.TryRemove(new KeyValuePair<Guid, (string, DateTime)>(clientId, requester));
        }
    }

    private sealed class Session(AutomationRunTag? tag, DateTime startedUtc)
    {
        public AutomationRunTag? Tag { get; } = tag;
        public DateTime StartedUtc { get; } = startedUtc;
        public volatile bool KioskReportedReplay;
    }
}
