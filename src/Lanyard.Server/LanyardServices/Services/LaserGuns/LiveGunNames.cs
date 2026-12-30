using System.Collections.Concurrent;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.LaserGuns;

/// <summary>Gun names for live scores, kept in memory because a kiosk reports up to four times a second.</summary>
public interface ILiveGunNames
{
    /// <summary>Never fails: with the database down, the guns go by number (or by the last names read).</summary>
    Task<GunNameLookup> ForKioskAsync(Guid clientId);

    /// <summary>Reads them again next time, after a name or a kiosk's location changes.</summary>
    void Clear();
}

public sealed class LiveGunNames(ISystemDbContextFactory factory, TimeProvider time, ILogger<LiveGunNames> logger) : ILiveGunNames
{
    // The kiosk's settings page clears them, so this covers a kiosk moved some other way.
    private static readonly TimeSpan KeepFor = TimeSpan.FromSeconds(15);

    // After a failed read. Long enough not to hold up every score while the database is down.
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(5);

    // A game must not wait on its guns' names.
    private static readonly TimeSpan LoadTimeout = TimeSpan.FromSeconds(2);

    private sealed record Entry(GunNameLookup Names, DateTimeOffset Until, int Version);

    private readonly ConcurrentDictionary<Guid, Entry> _byKiosk = new();
    private int _version;

    public async Task<GunNameLookup> ForKioskAsync(Guid clientId)
    {
        // Taken before reading, so names read while someone saves count as out of date.
        int version = Volatile.Read(ref _version);

        if (_byKiosk.TryGetValue(clientId, out Entry? entry) && entry.Version == version && time.GetUtcNow() < entry.Until)
        {
            return entry.Names;
        }

        GunNameLookup names;
        TimeSpan keepFor = KeepFor;

        try
        {
            using CancellationTokenSource timeout = new(LoadTimeout);
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(timeout.Token);
            names = await GunNameLookup.LoadAsync(ctx, [clientId], timeout.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't read the gun names for client {ClientId}", clientId);
            names = entry?.Names ?? GunNameLookup.Empty;
            keepFor = RetryAfter;
        }

        _byKiosk[clientId] = new Entry(names, time.GetUtcNow() + keepFor, version);

        return names;
    }

    public void Clear() => Interlocked.Increment(ref _version);
}
