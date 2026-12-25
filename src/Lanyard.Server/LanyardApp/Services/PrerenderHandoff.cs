using System.Security.Claims;
using Microsoft.Extensions.Caching.Memory;

namespace Lanyard.App.Services;

/// <summary>
/// Hands what a component loaded for the first HTML over to the same component when the page goes live.
/// </summary>
/// <remarks>
/// Blazor builds a page twice: once for the HTML and again when the browser connects. Without this the
/// second time starts empty, so what was already on screen goes blank until the same queries have run
/// again. Keep the key in a [PersistentState(RestoreBehavior = RestoreBehavior.SkipLastSnapshot)]
/// property: only the key goes to the browser, never the data, so there is no limit on its size or
/// shape. Take it before the first await in OnInitializedAsync, or the empty state is drawn after all.
/// </remarks>
public interface IPrerenderHandoff
{
    string? Leave<T>(ClaimsPrincipal user, T data) where T : class;

    // Null when there's nothing to take: load it as usual.
    T? Take<T>(ClaimsPrincipal user, string? key) where T : class;
}

public sealed class PrerenderHandoff(IMemoryCache cache) : IPrerenderHandoff
{
    // Long enough for a slow phone to connect. A page restored later than this loads afresh.
    public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    private sealed record Parcel(string UserId, object Data);

    public string? Leave<T>(ClaimsPrincipal user, T data) where T : class
    {
        if (UserId(user) is not string userId)
        {
            return null;
        }

        string key = Guid.NewGuid().ToString("N");
        cache.Set(CacheKey(key), new Parcel(userId, data), Ttl);

        return key;
    }

    public T? Take<T>(ClaimsPrincipal user, string? key) where T : class
    {
        if (string.IsNullOrEmpty(key) || !cache.TryGetValue(CacheKey(key), out Parcel? parcel) || parcel is null)
        {
            return null;
        }

        // Once only: the data belongs to the component that takes it, which may change it.
        cache.Remove(CacheKey(key));

        return parcel.UserId == UserId(user) ? parcel.Data as T : null;
    }

    private static string? UserId(ClaimsPrincipal user) => user.FindFirst(ClaimTypes.NameIdentifier)?.Value;

    private static string CacheKey(string key) => $"prerender-handoff:{key}";
}
