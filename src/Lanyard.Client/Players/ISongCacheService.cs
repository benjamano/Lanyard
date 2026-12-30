using Lanyard.Infrastructure.DTO;
using Lanyard.Shared.DTO;

public interface ISongCacheService
{
    /// <summary>
    /// Updates the maximum disk space the cache may use.
    /// </summary>
    void UpdateCacheLimit(int cacheLimitMb);

    /// <summary>
    /// Returns a local file path if the song is cached, otherwise downloads it first.
    /// Falls back to the API URL if caching is not possible (no space).
    /// </summary>
    /// <remarks>
    /// Cancelling only stops this caller waiting; a download that's started carries on into the
    /// cache, so asking for the song again soon after is quick.
    /// </remarks>
    Task<string> GetAudioSourceAsync(Guid songId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts a background download of a song without blocking.
    /// No-op if the song is already cached.
    /// </summary>
    void PreCacheInBackground(Guid songId);

    /// <summary>
    /// Marks the given song as the one currently loaded/playing, protecting its cached file
    /// from LRU eviction while another song is being downloaded in the background.
    /// </summary>
    void SetActiveSong(Guid songId);

    /// <summary>
    /// The song couldn't be played, so its saved copy may be the damaged one. Downloads another in
    /// the background, and uses it the next time the song is wanted. The old copy stays until then,
    /// in case the server can't be reached.
    /// </summary>
    void ReplaceSavedCopy(Guid songId);

    Result<IEnumerable<CachedSongDTO>> GetCachedSongs();
}
