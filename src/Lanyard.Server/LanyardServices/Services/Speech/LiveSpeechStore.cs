using Microsoft.Extensions.Caching.Memory;

namespace Lanyard.Application.Services.Speech;

/// <summary>
/// Live announcements ("{party.child-name}'s party...") filled in for a play, held in memory for
/// the few seconds until the kiosk fetches them, and at most ten minutes. They can name a child, so
/// they're never written to the database, the file store or the logs.
/// </summary>
public interface ILiveSpeechStore
{
    /// <returns>The id the kiosk fetches it by (the first 32 hex characters of the render key).</returns>
    string Add(Guid clipId, int companyId, RenderedSpeech speech);

    /// <summary>Null unless the render belongs to that clip and company.</summary>
    byte[]? Get(Guid clipId, int companyId, string id);
}

public sealed class LiveSpeechStore : ILiveSpeechStore, IDisposable
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(10);
    private const long CacheBytes = 32L * 1024 * 1024;

    private sealed record Entry(byte[] Wav, Guid ClipId, int CompanyId);

    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = CacheBytes });

    public string Add(Guid clipId, int companyId, RenderedSpeech speech)
    {
        string id = speech.RenderKey[..32];
        MemoryCacheEntryOptions options = new() { AbsoluteExpirationRelativeToNow = KeepFor, Size = speech.Wav.Length };

        _cache.Set(id, new Entry(speech.Wav, clipId, companyId), options);

        // A full size-limited cache turns new entries away; drop the oldest half and try again.
        if (!_cache.TryGetValue(id, out _))
        {
            _cache.Compact(0.5);
            _cache.Set(id, new Entry(speech.Wav, clipId, companyId), options);
        }

        return id;
    }

    public byte[]? Get(Guid clipId, int companyId, string id) =>
        _cache.TryGetValue(id, out Entry? entry) && entry is not null && entry.ClipId == clipId && entry.CompanyId == companyId
            ? entry.Wav
            : null;

    public void Dispose() => _cache.Dispose();
}
