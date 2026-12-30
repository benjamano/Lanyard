using Lanyard.Application.Services;
using Lanyard.Application.Services.LaserArena;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;

namespace Lanyard.App.Components.Dashboards.Widgets;

/// <summary>
/// One kiosk's laser game, for the widgets that show it, so they all say the same when the kiosk is lost.
/// It has the arena screen's limits: a game nobody is reporting on is out of date, then dropped.
/// </summary>
/// <remarks>
/// The store forgets a disconnected kiosk, so a dashboard opened after that has no status to show.
/// Everything but the constructor and <see cref="Dispose"/> runs on the page's own thread.
/// </remarks>
public sealed class LaserGameFollower : IDisposable
{
    /// <summary>How long a game may be quiet before the box has given it a time, which can take about 15 seconds.</summary>
    private static readonly TimeSpan QuietStart = TimeSpan.FromSeconds(30);

    private readonly ILaserGameStatusStore _store;
    private readonly Func<Action, Task> _onPage;
    private readonly Action _changed;
    private readonly System.Timers.Timer _silenceTimer = new(250);

    private LaserGameStatusDTO? _finished;
    private bool _disconnected;
    private bool _disposed;

    /// <param name="onPage">The component's InvokeAsync. Updates arrive on the hub's threads.</param>
    /// <param name="changed">Called on the page's thread after anything here changes, except by <see cref="Watch"/>.</param>
    public LaserGameFollower(ILaserGameStatusStore store, Func<Action, Task> onPage, Action changed)
    {
        (_store, _onPage, _changed) = (store, onPage, changed);

        _store.OnStatusUpdated += HandleStatusUpdated;
        _store.OnStatusRemoved += HandleStatusRemoved;
        _silenceTimer.Elapsed += (_, _) => Post(() =>
        {
            if (CheckForSilence())
            {
                _changed();
            }
        });
    }

    public Guid? ClientId { get; private set; }

    public LaserGameStatusDTO? Status { get; private set; }

    /// <summary>
    /// The status whose scores to show. A finished game's stay up when its kiosk is lost, as people may still
    /// be reading them.
    /// </summary>
    public LaserGameStatusDTO? Scores => Status ?? _finished;

    /// <summary>The kiosk was lost, or went quiet, part-way through the game in <see cref="Status"/>.</summary>
    public bool OutOfDate { get; private set; }

    /// <summary>Starts again if this is a different kiosk, and returns whether it was.</summary>
    public bool Watch(Guid? clientId)
    {
        if (clientId == ClientId)
        {
            return false;
        }

        ClientId = clientId;
        _finished = null;
        _disconnected = false;
        Status = clientId is Guid id && _store.TryGetStatus(id, out LaserGameStatusDTO? status) ? status : null;
        CheckForSilence();

        return true;
    }

    private void HandleStatusUpdated(LaserGameStatusDTO status)
    {
        if (status.ClientId != ClientId)
        {
            return;
        }

        Post(() =>
        {
            // The designer may have picked another kiosk since.
            if (status.ClientId == ClientId)
            {
                Status = status;
                _finished = null;
                _disconnected = false;
                CheckForSilence();
                _changed();
            }
        });
    }

    private void HandleStatusRemoved(Guid clientId) => Post(() =>
    {
        if (clientId == ClientId)
        {
            _disconnected = true;

            if (CheckForSilence())
            {
                _changed();
            }
        }
    });

    // Only a game can go quiet: the kiosk says "get ready" once, and then nothing until it starts.
    private bool CheckForSilence()
    {
        (LaserGameStatusDTO? statusBefore, bool outOfDateBefore) = (Status, OutOfDate);
        bool inGame = Status?.Status == GameStatus.InGame;
        TimeSpan silence = inGame ? DateTime.UtcNow - Status!.LastUpdateUtc : TimeSpan.Zero;

        if ((_disconnected && !inGame) || silence >= ArenaScreenDirector.GiveUpAfter)
        {
            _finished = inGame ? null : Status ?? _finished;
            Status = null;
        }

        inGame &= Status is not null;
        OutOfDate = inGame && (_disconnected || silence >= (Status!.TimeRemainingSeconds > 0 ? ArenaScreenDirector.StaleAfter : QuietStart));

        if (!_disposed)
        {
            _silenceTimer.Enabled = inGame;
        }

        return Status != statusBefore || OutOfDate != outOfDateBefore;
    }

    private void Post(Action action) => _ = _onPage(() =>
    {
        if (!_disposed)
        {
            action();
        }
    });

    public void Dispose()
    {
        _disposed = true;
        _store.OnStatusUpdated -= HandleStatusUpdated;
        _store.OnStatusRemoved -= HandleStatusRemoved;
        _silenceTimer.Dispose();
    }
}
