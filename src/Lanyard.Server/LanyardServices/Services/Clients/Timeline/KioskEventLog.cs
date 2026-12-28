using System.Collections.Concurrent;
using System.Threading.Channels;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.Extensions.Hosting;

namespace Lanyard.Application.Services.Clients;

/// <summary>
/// Notes what happens to kiosks, for their timelines. Every method returns at once and never
/// throws: the writing is done later by <see cref="KioskEventHostedService"/>, and if the database
/// can't keep up it's the timeline that goes short, not the kiosk.
/// </summary>
public interface IKioskEventLog
{
    void Connected(Guid clientId, string? versionBefore, string? version);
    void Disconnected(Guid clientId);
    void Restarted(Guid clientId, KioskRestart restart);
    void CameraLost(Guid clientId);

    /// <summary>A camera picture started. Only noted if the camera had been lost.</summary>
    void CameraBack(Guid clientId);

    void ScreenStarted(Guid clientId, int displayIndex, Guid showId);
    void ScreenStopped(Guid clientId, int displayIndex, Guid showId);
    void GameStarted(Guid clientId);
    void GameEnded(Guid clientId, int guns);
}

public sealed class KioskEventLog(TimeProvider timeProvider, IHostApplicationLifetime lifetime) : IKioskEventLog
{
    public const int Capacity = 5000;

    // A kiosk that was only waiting for the server is back well within this.
    private static readonly TimeSpan BackAfterServerRestart = TimeSpan.FromMinutes(5);

    private readonly DateTime _serverStartedUtc = timeProvider.GetUtcNow().UtcDateTime;
    private readonly ConcurrentDictionary<Guid, bool> _connectedBefore = new();

    // Several screens can watch one camera, and each keeps retrying: losing it is still one event.
    private readonly ConcurrentDictionary<Guid, bool> _cameraLost = new();

    private readonly Channel<KioskEvent> _events = Channel.CreateBounded<KioskEvent>(
        new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });

    private long _dropped;

    public ChannelReader<KioskEvent> Events => _events.Reader;

    /// <summary>How many events there was no room for since this was last asked.</summary>
    public long TakeDropped() => Interlocked.Exchange(ref _dropped, 0);

    public void Connected(Guid clientId, string? versionBefore, string? version)
    {
        bool firstTime = _connectedBefore.TryAdd(clientId, true);
        bool serverRestarted = firstTime && Now - _serverStartedUtc < BackAfterServerRestart;

        Add(new KioskEvent { ClientId = clientId, Kind = KioskEventKind.Connected, Cause = serverRestarted ? KioskEventCause.ServerRestarted : null });

        if (versionBefore is not null && version is not null && versionBefore != version)
        {
            Add(new KioskEvent { ClientId = clientId, Kind = KioskEventKind.VersionChanged, FromVersion = versionBefore, ToVersion = version });
        }
    }

    public void Disconnected(Guid clientId) => Add(new KioskEvent
    {
        ClientId = clientId,
        Kind = KioskEventKind.Disconnected,
        Cause = lifetime.ApplicationStopping.IsCancellationRequested ? KioskEventCause.ServerRestarted : null
    });

    public void Restarted(Guid clientId, KioskRestart restart) => Add(new KioskEvent
    {
        ClientId = clientId,
        AtUtc = restart.AtUtc,
        Kind = restart.WholePc ? KioskEventKind.PcRestarted : KioskEventKind.AppRestarted,
        Cause = restart.Cause
    });

    public void CameraLost(Guid clientId)
    {
        if (_cameraLost.TryAdd(clientId, true))
        {
            Add(new KioskEvent { ClientId = clientId, Kind = KioskEventKind.CameraLost });
        }
    }

    public void CameraBack(Guid clientId)
    {
        if (_cameraLost.TryRemove(clientId, out _))
        {
            Add(new KioskEvent { ClientId = clientId, Kind = KioskEventKind.CameraBack });
        }
    }

    public void ScreenStarted(Guid clientId, int displayIndex, Guid showId) =>
        Add(new KioskEvent { ClientId = clientId, Kind = KioskEventKind.ScreenStarted, DisplayIndex = displayIndex, ShowId = showId });

    public void ScreenStopped(Guid clientId, int displayIndex, Guid showId) =>
        Add(new KioskEvent { ClientId = clientId, Kind = KioskEventKind.ScreenStopped, DisplayIndex = displayIndex, ShowId = showId });

    public void GameStarted(Guid clientId) => Add(new KioskEvent { ClientId = clientId, Kind = KioskEventKind.GameStarted });

    public void GameEnded(Guid clientId, int guns) => Add(new KioskEvent { ClientId = clientId, Kind = KioskEventKind.GameEnded, GunCount = guns });

    private DateTime Now => timeProvider.GetUtcNow().UtcDateTime;

    private void Add(KioskEvent entry)
    {
        entry.Id = Guid.NewGuid();

        if (entry.AtUtc == default)
        {
            entry.AtUtc = Now;
        }

        if (!_events.Writer.TryWrite(entry))
        {
            Interlocked.Increment(ref _dropped);
        }
    }
}
