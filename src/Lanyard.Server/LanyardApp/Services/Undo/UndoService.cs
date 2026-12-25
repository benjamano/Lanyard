using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;

namespace Lanyard.App.Services.Undo;

// See IUndoService for what this is for. Scoped: one per circuit.
//
// One offer at a time. Held actions are carried out one after another, in the order they were
// asked for, on the circuit they came from (through the dispatcher the toast hands over), because
// the services they call belong to that circuit.
public sealed class UndoService(TimeProvider time, ILogger<UndoService> logger, UndoShutdownFlush? shutdown = null) : IUndoService, IDisposable
{
    // How long Undo is offered for. The toast's ring empties over the same time (--ly-undo-window
    // in lanyard-ui.css).
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(8);

    // The longest that resting the pointer or the keyboard on the toast can hold an action back,
    // added up over the toast's life. After that the clock carries on whatever they do: nothing
    // should wait for good because a mouse was left where the toast came up.
    public static readonly TimeSpan LongestPause = TimeSpan.FromSeconds(60);

    // How long "Undone" stays up after Undo.
    public static readonly TimeSpan Confirmation = TimeSpan.FromSeconds(2.5);

    // Two removals closer together than this are taken as one double-click, or one press of a key
    // landing twice, and the second isn't acted on. By the time it arrives the list has moved up,
    // so it would take the next row and settle the first for good.
    public static readonly TimeSpan RepeatGuard = TimeSpan.FromMilliseconds(500);

    private const string UnexpectedFailure = "Something went wrong, so that wasn't done. Try it again.";

    private readonly TimeProvider _time = time;
    private readonly ILogger<UndoService> _logger = logger;
    private readonly UndoShutdownFlush? _shutdown = shutdown;

    private readonly Lock _lock = new();
    private readonly HashSet<string> _held = new(StringComparer.Ordinal);

    private Pending? _pending;
    private ITimer? _timer;

    // Which timer is the running one. A timer that has been stopped can still call back, if it
    // had already set off; its ticket is out of date by then, so it is ignored.
    private long _ticket;

    // When the last offer was taken up, for RepeatGuard.
    private long? _offeredAt;

    // Leave guards that have been asked whether a navigation may go ahead and haven't answered.
    private int _decidingToLeave;
    private Task _tail = Task.CompletedTask;
    private int _inFlight;
    private long _lastId;
    private bool _disposed;
    private volatile UndoToast? _current;
    private Func<Func<Task>, Task>? _dispatch;

    public UndoToast? Current => _current;

    public bool IsAvailable => _dispatch is not null;

    public event Action? Changed;

    public event Action<string>? Failed;

    public bool IsHeld(string key)
    {
        lock (_lock)
        {
            return _held.Contains(key);
        }
    }

    public bool IsDecidingToLeave
    {
        get
        {
            lock (_lock)
            {
                return _decidingToLeave > 0;
            }
        }
    }

    public IDisposable DecidingToLeave()
    {
        lock (_lock)
        {
            _decidingToLeave++;
        }

        return new LeaveDecision(this);
    }

    public IDisposable Attach(Func<Func<Task>, Task> dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);

        // The newest toast wins: a layout can be replaced before the old one has been disposed.
        _dispatch = dispatcher;

        return new Attachment(this, dispatcher);
    }

    public bool Offer(UndoRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        Pending? earlier;

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (IsRepeatLocked(request))
            {
                return false;
            }

            _offeredAt = _time.GetTimestamp();
            earlier = TakePendingLocked();

            // Also clears an "Undone" that was still showing.
            StopTimerLocked();

            Pending pending = new(++_lastId, request) { PauseLeft = LongestPause };
            _pending = pending;

            foreach (string key in request.Keys)
            {
                _held.Add(key);
            }

            _current = new UndoToast(pending.Id, UndoMessage.Shorten(request.Message), CanUndo: true, IsPaused: false);
            StartWindowLocked(pending, Window);
            TrackLocked();
        }

        // One Undo at a time: offering another settles the one before it.
        if (earlier is not null)
        {
            _ = SettleAsync(earlier);
        }

        Changed?.Invoke();

        return true;
    }

    public async Task<bool> UndoAsync()
    {
        Pending? pending;

        lock (_lock)
        {
            pending = TakePendingLocked();

            if (pending is null)
            {
                return false;
            }

            // Nothing was done, so there is nothing to reverse: it simply never happens.
            ReleaseLocked(pending);

            long id = ++_lastId;

            _current = new UndoToast(id, pending.Request.UndoneMessage, CanUndo: false, IsPaused: false);
            StartTimerLocked(Confirmation);
            TrackLocked();
        }

        Changed?.Invoke();

        await RefreshAsync(pending.Request);

        return true;
    }

    public Task FlushAsync()
    {
        Pending? pending;

        lock (_lock)
        {
            pending = TakePendingLocked();
        }

        if (pending is not null)
        {
            _ = SettleAsync(pending);
            Changed?.Invoke();
        }

        lock (_lock)
        {
            // Everything on its way through, this one last.
            return _tail;
        }
    }

    public void Pause()
    {
        lock (_lock)
        {
            if (_pending is not { IsPaused: false } pending || pending.PauseLeft <= TimeSpan.Zero)
            {
                return;
            }

            TimeSpan left = pending.Remaining - _time.GetElapsedTime(pending.StartedAt);

            pending.Remaining = left > TimeSpan.Zero ? left : TimeSpan.Zero;
            pending.IsPaused = true;
            pending.PausedAt = _time.GetTimestamp();
            _current = _current is null ? null : _current with { IsPaused = true };

            // The pause has a clock of its own: see LongestPause.
            StartTimerLocked(pending.PauseLeft);
        }

        Changed?.Invoke();
    }

    public void Resume()
    {
        lock (_lock)
        {
            if (_pending is not { IsPaused: true } pending)
            {
                return;
            }

            EndPauseLocked(pending);
        }

        Changed?.Invoke();
    }

    public void Dispose()
    {
        Pending? dropped;

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            dropped = TakePendingLocked();
            StopTimerLocked();
            _current = null;
            _held.Clear();
            _shutdown?.Forget(this);
        }

        _dispatch = null;

        if (dropped is not null)
        {
            // UndoCircuitHandler flushes before a circuit's services go, so this is a scope that
            // ended some other way. The services the action needs have gone with it.
            _logger.LogWarning("A session ended with an action still held back for Undo, so it was not carried out");
        }
    }

    private void OnTimer(object? state)
    {
        long ticket = (long)state!;
        Pending? due = null;
        bool changed = false;

        lock (_lock)
        {
            if (_disposed || ticket != _ticket)
            {
                return;
            }

            if (_pending is { IsPaused: true } paused)
            {
                // Resting on the toast has held it back for as long as it can.
                EndPauseLocked(paused);
                paused.PauseLeft = TimeSpan.Zero;
                changed = true;
            }
            else if (_pending is not null)
            {
                due = TakePendingLocked();
                changed = true;
            }
            else if (_current is { CanUndo: false })
            {
                // "Undone" has had its moment.
                StopTimerLocked();
                _current = null;
                changed = true;
            }
        }

        if (due is not null)
        {
            _ = SettleAsync(due);
        }

        if (changed)
        {
            Changed?.Invoke();
        }
    }

    // The toast went without Undo, or they moved on: it now happens, in its turn.
    private Task SettleAsync(Pending pending)
    {
        Task previous;
        TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_lock)
        {
            previous = _tail;
            _tail = done.Task;
            _inFlight++;
            TrackLocked();
        }

        return RunAsync();

        async Task RunAsync()
        {
            try
            {
                await previous.ConfigureAwait(false);

                Func<Func<Task>, Task>? dispatch = _dispatch;

                if (dispatch is null)
                {
                    await CommitAsync(pending).ConfigureAwait(false);
                }
                else
                {
                    await dispatch(() => CommitAsync(pending)).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                // CommitAsync deals with whatever the action throws, so this is the circuit itself
                // refusing the work.
                _logger.LogError(ex, "An action held back for Undo could not be run");
            }
            finally
            {
                lock (_lock)
                {
                    ReleaseLocked(pending);
                    _inFlight--;
                    TrackLocked();
                }

                done.SetResult();
            }
        }
    }

    private async Task CommitAsync(Pending pending)
    {
        string? error;

        try
        {
            error = await pending.Request.Commit();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An action held back for Undo threw when it was carried out");
            error = UnexpectedFailure;
        }

        lock (_lock)
        {
            ReleaseLocked(pending);
        }

        if (error is null)
        {
            // The row has been off screen since it was offered: nothing more to show.
            return;
        }

        _logger.LogWarning("An action held back for Undo failed when it was carried out: {Error}", error);

        await RefreshAsync(pending.Request);
        Failed?.Invoke(error);
    }

    private async Task RefreshAsync(UndoRequest request)
    {
        if (!request.Refresh.HasDelegate)
        {
            return;
        }

        try
        {
            await request.Refresh.InvokeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "A page couldn't load again after an Undo");
        }
    }

    // The same click or key press landing twice, which must not count as a second removal.
    private bool IsRepeatLocked(UndoRequest request)
    {
        foreach (string key in request.Keys)
        {
            // The row is already on its way out. Their screen hadn't caught up, so they pressed
            // again; taking it up would settle the first offer with its own echo.
            if (_held.Contains(key))
            {
                return true;
            }
        }

        return _offeredAt is long last && _time.GetElapsedTime(last) < RepeatGuard;
    }

    private Pending? TakePendingLocked()
    {
        Pending? pending = _pending;

        if (pending is null)
        {
            return null;
        }

        _pending = null;
        _current = null;
        StopTimerLocked();

        return pending;
    }

    private void StartWindowLocked(Pending pending, TimeSpan due)
    {
        pending.Remaining = due;
        pending.StartedAt = _time.GetTimestamp();
        StartTimerLocked(due);
    }

    // The window carries on from where the pause caught it, with that much less left to pause with.
    private void EndPauseLocked(Pending pending)
    {
        TimeSpan left = pending.PauseLeft - _time.GetElapsedTime(pending.PausedAt);

        pending.PauseLeft = left > TimeSpan.Zero ? left : TimeSpan.Zero;
        pending.IsPaused = false;
        _current = _current is null ? null : _current with { IsPaused = false };
        StartWindowLocked(pending, pending.Remaining);
    }

    private void StartTimerLocked(TimeSpan due)
    {
        StopTimerLocked();
        _timer = _time.CreateTimer(OnTimer, _ticket, due, Timeout.InfiniteTimeSpan);
    }

    private void StopTimerLocked()
    {
        _timer?.Dispose();
        _timer = null;
        _ticket++;
    }

    // Once only: by the time a failed action has been tidied up, the same row may be held again.
    private void ReleaseLocked(Pending pending)
    {
        if (pending.IsReleased)
        {
            return;
        }

        pending.IsReleased = true;

        foreach (string key in pending.Request.Keys)
        {
            _held.Remove(key);
        }
    }

    // Keeps the shutdown flush pointed at this session only while it has something to lose.
    private void TrackLocked()
    {
        if (_shutdown is null)
        {
            return;
        }

        if (!_disposed && (_pending is not null || _inFlight > 0))
        {
            _shutdown.Track(this);
        }
        else
        {
            _shutdown.Forget(this);
        }
    }

    private sealed class Pending(long id, UndoRequest request)
    {
        public long Id { get; } = id;

        public UndoRequest Request { get; } = request;

        public TimeSpan Remaining { get; set; }

        public long StartedAt { get; set; }

        public bool IsPaused { get; set; }

        public long PausedAt { get; set; }

        // How much of LongestPause this offer has left.
        public TimeSpan PauseLeft { get; set; }

        public bool IsReleased { get; set; }
    }

    private sealed class Attachment(UndoService owner, Func<Func<Task>, Task> dispatcher) : IDisposable
    {
        public void Dispose() => Interlocked.CompareExchange(ref owner._dispatch, null, dispatcher);
    }

    private sealed class LeaveDecision(UndoService owner) : IDisposable
    {
        private int _answered;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _answered, 1) == 1)
            {
                return;
            }

            lock (owner._lock)
            {
                owner._decidingToLeave--;
            }
        }
    }
}
