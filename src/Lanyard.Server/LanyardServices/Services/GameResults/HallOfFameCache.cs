using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Lanyard.Application.Services;

// Singleton. Every Hall of Fame and Arena screen in every circuit (kiosk displays, staff home, the
// editor) reads through here, so an open dashboard costs next to nothing between games instead of a
// query or more a minute each. See IHallOfFameCache.Invalidate for what changes a leaderboard.
public sealed class HallOfFameCache(IMemoryCache cache, ILogger<HallOfFameCache> logger) : IHallOfFameCache
{
    // Only bounds staleness from writes this process never saw (a manual DB edit, another
    // instance). Normal changes arrive through Invalidate.
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);

    private readonly IMemoryCache _cache = cache;
    private readonly ILogger<HallOfFameCache> _logger = logger;

    // One token per company, attached to each of its entries, so Invalidate drops that company's
    // whole set (every kiosk and period) without having to know the keys.
    private readonly Dictionary<int, CancellationTokenSource> _companyTokens = new();

    // Makes the look-up-or-create step atomic, so a burst of misses (every widget reloading after
    // a game ends) shares one load instead of each running its own queries. Guards the tokens too.
    private readonly Lock _gate = new();

    public event Action<int>? Changed;

    public async Task<T> GetOrLoadAsync<T>(int companyId, Guid? clientId, DateTime? fromUtc, Func<Task<T>> load) where T : class
    {
        // The window's start is in the key rather than the period, so "Today" becomes a new entry
        // at midnight instead of serving yesterday's rows until the next game.
        string key = $"hall-of-fame:{typeof(T)}:{companyId}:{clientId?.ToString() ?? "all"}:{fromUtc?.Ticks.ToString() ?? "all"}";

        Lazy<Task<T>> entry;

        lock (_gate)
        {
            if (!_cache.TryGetValue(key, out entry!))
            {
                // Off the caller's circuit: every screen waits on this load, so it mustn't queue behind
                // whatever the page that asked first is busy with.
                entry = new Lazy<Task<T>>(() => Task.Run(load));

                if (!_companyTokens.TryGetValue(companyId, out CancellationTokenSource? companyToken))
                {
                    _companyTokens[companyId] = companyToken = new CancellationTokenSource();
                }

                MemoryCacheEntryOptions options = new MemoryCacheEntryOptions()
                    .SetAbsoluteExpiration(CacheTtl)
                    .AddExpirationToken(new CancellationChangeToken(companyToken.Token));

                _cache.Set(key, entry, options);
            }
        }

        try
        {
            return await entry.Value;
        }
        catch
        {
            // Don't hold on to a failure: the next caller should get a fresh attempt, not the
            // same exception for the next ten minutes.
            lock (_gate)
            {
                if (_cache.TryGetValue(key, out Lazy<Task<T>>? current) && ReferenceEquals(current, entry))
                {
                    _cache.Remove(key);
                }
            }

            throw;
        }
    }

    public void Invalidate(int companyId)
    {
        // Not disposed: a reader may have fetched this source a moment ago and still be about to
        // read its Token. Without a timer a CancellationTokenSource holds nothing that needs it.
        lock (_gate)
        {
            if (_companyTokens.Remove(companyId, out CancellationTokenSource? companyToken))
            {
                companyToken.Cancel();
            }
        }

        _logger.LogInformation("Hall of Fame cache invalidated for company {CompanyId}", companyId);

        // One at a time: whoever called has already saved, and a screen that has just closed mustn't
        // turn that into a failure or keep the news from the rest.
        foreach (Action<int> tell in Delegate.EnumerateInvocationList(Changed))
        {
            try
            {
                tell(companyId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "A screen couldn't be told that company {CompanyId}'s Hall of Fame changed", companyId);
            }
        }
    }
}
