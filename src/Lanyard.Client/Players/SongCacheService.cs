using Lanyard.Client.Security;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Music;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using Timer = System.Threading.Timer;

public class SongCacheService : ISongCacheService, IDisposable
{
    private readonly ILogger<SongCacheService> _logger;
    private readonly HttpClient _httpClient;
    private readonly string _cacheDir;
    private readonly string _metadataFile;
    private ConcurrentDictionary<Guid, DateTime> _lastAccessed = new();
    private long _cacheLimitBytes = 500L * 1024 * 1024;
    private Guid? _activeSongId;

    // New copies of songs whose saved one wouldn't play. Swapped in when the song is next wanted,
    // because the player may have the old file open until then.
    private static readonly TimeSpan ReplacementWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReplaceAgainAfter = TimeSpan.FromHours(1);
    private static readonly TimeSpan ReplacementTimeout = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<Guid, Task> _replacements = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _replacedAt = new();

    // Songs that won't play, with no room for another copy beside the saved one. That one is deleted
    // when the song is next wanted, which makes room to download or stream it.
    private readonly ConcurrentDictionary<Guid, bool> _noRoomToReplace = new();
    private readonly object _evictLock = new();

    // One download per song, shared by everyone who wants it (see SharedDownloads). Pre-caching
    // the next song takes this single slot; a song someone actually asked for never waits for it.
    private readonly SharedDownloads<string?> _downloads = new();
    private readonly SemaphoreSlim _backgroundSlot = new(1, 1);

    // Kept as a running total rather than re-listing the cache folder on every download and
    // eviction step.
    private long _cacheBytes;
    private readonly object _sizeLock = new();

    // Access times are written out every so often, not on every cache hit.
    private static readonly TimeSpan MetadataSaveInterval = TimeSpan.FromSeconds(30);
    private readonly Timer _metadataTimer;
    private int _metadataDirty;

    public SongCacheService(ILogger<SongCacheService> logger, IHttpClientFactory httpClientFactory)
    {
        _logger = logger;
        _httpClient = httpClientFactory.CreateClient();

        _cacheDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            "LanyardCache");
        _metadataFile = Path.Combine(_cacheDir, "cache-metadata.json");

        Directory.CreateDirectory(_cacheDir);
        DeleteUnfinishedFiles();
        LoadMetadata();
        _cacheBytes = MeasureCacheSize();

        _metadataTimer = new Timer(_ => SaveMetadataIfDirty(), null, MetadataSaveInterval, MetadataSaveInterval);
    }

    // A limit at or near zero makes EnsureSpaceAvailable never succeed, silently disabling the
    // cache and forcing every track to stream directly - guard against that regardless of what
    // the server sends.
    private const int MinCacheLimitMb = 50;

    public void UpdateCacheLimit(int cacheLimitMb)
    {
        int clampedMb = Math.Max(MinCacheLimitMb, cacheLimitMb);
        _cacheLimitBytes = (long)clampedMb * 1024 * 1024;
        _logger.LogInformation("SongCache: Cache limit set to {Mb}MB", clampedMb);
    }

    public async Task<string> GetAudioSourceAsync(Guid songId, CancellationToken cancellationToken = default)
    {
        string cachedPath = GetCachePath(songId);

        await UseReplacementAsync(songId, cancellationToken);

        if (File.Exists(cachedPath))
        {
            _logger.LogInformation("SongCache: Cache hit for {SongId}", songId);
            UpdateAccessTime(songId);
            return cachedPath;
        }

        _logger.LogInformation("SongCache: Cache miss for {SongId}, downloading", songId);

        string? downloaded = await _downloads.GetOrStartAsync(songId, () => DownloadToCache(songId), cancellationToken);

        // Streamed by Media Foundation, which can't send headers: a media token goes in the URL.
        return downloaded ?? await KioskMediaTokens.AppendToAsync(BuildApiUrl(songId));
    }

    public void ReplaceSavedCopy(Guid songId)
    {
        // A song that was streamed has no saved copy to blame.
        if (!File.Exists(GetCachePath(songId)))
        {
            return;
        }

        // If the server's file is the damaged one, downloading it every time round won't help.
        if (_replacedAt.TryGetValue(songId, out DateTime replacedAt) && DateTime.UtcNow - replacedAt < ReplaceAgainAfter)
        {
            return;
        }

        _replacedAt[songId] = DateTime.UtcNow;
        _replacements[songId] = Task.Run(() => DownloadReplacementAsync(songId));
    }

    private async Task DownloadReplacementAsync(Guid songId)
    {
        string path = GetReplacementPath(songId);
        string tempPath = path + ".tmp";

        try
        {
            if (!EnsureSpaceAvailable())
            {
                _replacedAt.TryRemove(songId, out _);
                _noRoomToReplace[songId] = true;
                _logger.LogWarning("SongCache: Not enough space to download another copy of {SongId}, which wouldn't play", songId);
                return;
            }

            // A connection that dies part of the way through would otherwise be waited for for ever.
            using CancellationTokenSource timeout = new(ReplacementTimeout);

            await DownloadAsync(songId, tempPath, timeout.Token);
            File.Move(tempPath, path, overwrite: true);
            _logger.LogInformation("SongCache: Downloaded another copy of {SongId}, which wouldn't play", songId);
        }
        catch (Exception ex)
        {
            // Tried again if the song fails again.
            _replacedAt.TryRemove(songId, out _);
            _logger.LogWarning(ex, "SongCache: Couldn't download another copy of {SongId}, which wouldn't play", songId);
            TryDelete(tempPath);
        }
    }

    // Left by a kiosk that was switched off during a download, or before a new copy was swapped in.
    // Nothing else looks for them, and they don't count towards the cache's size. A new copy that's
    // thrown away here is downloaded again if the old one still won't play.
    private void DeleteUnfinishedFiles()
    {
        foreach (string file in Directory.GetFiles(_cacheDir))
        {
            if (file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".new", StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(file);
            }
        }
    }

    private void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SongCache: Couldn't delete {File}", Path.GetFileName(file));
        }
    }

    private async Task UseReplacementAsync(Guid songId, CancellationToken cancellationToken)
    {
        if (_replacements.TryRemove(songId, out Task? downloading))
        {
            // Not for long, and only once: with the network down it would be silence for nothing.
            await Task.WhenAny(downloading, Task.Delay(ReplacementWait, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();

            if (!downloading.IsCompleted)
            {
                return;
            }
        }

        string replacement = GetReplacementPath(songId);
        bool delete = _noRoomToReplace.TryRemove(songId, out _);

        if (!File.Exists(replacement) && !delete)
        {
            return;
        }

        try
        {
            FileInfo old = new(GetCachePath(songId));
            long oldSize = old.Exists ? old.Length : 0;

            if (!File.Exists(replacement))
            {
                old.Delete();
                AddToCacheSize(-oldSize);
                return;
            }

            File.Move(replacement, old.FullName, overwrite: true);
            AddToCacheSize(new FileInfo(old.FullName).Length - oldSize);
        }
        catch (Exception ex)
        {
            // Left where it is for next time.
            _logger.LogWarning(ex, "SongCache: Couldn't swap in the new copy of {SongId}", songId);
        }
    }

    private string GetReplacementPath(Guid songId) => GetCachePath(songId) + ".new";

    public void SetActiveSong(Guid songId)
    {
        _activeSongId = songId;
    }

    public void PreCacheInBackground(Guid songId)
    {
        if (File.Exists(GetCachePath(songId)))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            // One pre-cache at a time, and never ahead of a song someone asked for: those don't
            // take this slot, and join this download if it's the same song.
            if (!await _backgroundSlot.WaitAsync(0))
            {
                return;
            }

            try
            {
                _logger.LogInformation("SongCache: Pre-caching {SongId} in background", songId);
                await _downloads.GetOrStartAsync(songId, () => DownloadToCache(songId));
            }
            finally
            {
                _backgroundSlot.Release();
            }
        });
    }

    private async Task<string?> DownloadToCache(Guid songId)
    {
        string cachedPath = GetCachePath(songId);
        string tempPath = cachedPath + ".tmp";

        try
        {
            if (File.Exists(cachedPath))
            {
                UpdateAccessTime(songId);
                return cachedPath;
            }

            if (!EnsureSpaceAvailable())
            {
                _logger.LogWarning("SongCache: Insufficient space to cache {SongId}, will stream directly", songId);
                return null;
            }

            await DownloadAsync(songId, tempPath, CancellationToken.None);

            File.Move(tempPath, cachedPath);
            AddToCacheSize(new FileInfo(cachedPath).Length);
            UpdateAccessTime(songId);

            _logger.LogInformation("SongCache: Cached {SongId}", songId);
            return cachedPath;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SongCache: Failed to download {SongId}", songId);

            // Or it goes on using space that isn't counted.
            TryDelete(tempPath);
            return null;
        }
    }

    private async Task DownloadAsync(Guid songId, string path, CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, BuildApiUrl(songId));
        KioskCredentials.ApplyTo(request);

        using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using FileStream file = File.Create(path);
        await response.Content.CopyToAsync(file, cancellationToken);
    }

    private bool EnsureSpaceAvailable()
    {
        const long MinFreeDiskBytes = 50L * 1024 * 1024;

        string? root = Path.GetPathRoot(_cacheDir);
        if (root == null) return false;

        DriveInfo drive = new(root);
        if (drive.AvailableFreeSpace < MinFreeDiskBytes)
        {
            return false;
        }

        if (CacheSize < _cacheLimitBytes)
        {
            return true;
        }

        // One at a time, or two downloads would each count the same deleted songs.
        lock (_evictLock)
        {
            if (CacheSize >= _cacheLimitBytes)
            {
                EvictLru();
            }

            return CacheSize < _cacheLimitBytes;
        }
    }

    private void EvictLru()
    {
        _logger.LogInformation("SongCache: Cache full, evicting least recently accessed songs");

        List<(Guid id, DateTime lastAccessed, string path, long size)> entries = [];

        foreach (string file in Directory.GetFiles(_cacheDir, "*.mp3"))
        {
            string name = Path.GetFileNameWithoutExtension(file);
            if (Guid.TryParse(name, out Guid id))
            {
                DateTime accessed = _lastAccessed.TryGetValue(id, out DateTime t) ? t : DateTime.MinValue;
                entries.Add((id, accessed, file, new FileInfo(file).Length));
            }
        }

        long targetSize = _cacheLimitBytes * 3 / 4;

        foreach ((Guid id, _, string path, long size) in entries.OrderBy(x => x.lastAccessed))
        {
            if (CacheSize <= targetSize) break;

            // Never evict the song that's currently loaded/playing - its file may still be
            // open for playback, and pulling it out from under the reader would stall playback.
            if (id == _activeSongId) continue;

            try
            {
                File.Delete(path);
                AddToCacheSize(-size);
                _lastAccessed.TryRemove(id, out _);
                TryDelete(GetReplacementPath(id));
                _logger.LogInformation("SongCache: Evicted {SongId}", id);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "SongCache: Failed to evict {SongId}", id);
            }
        }

        MarkMetadataDirty();
    }

    private long CacheSize
    {
        get
        {
            lock (_sizeLock)
            {
                return _cacheBytes;
            }
        }
    }

    private void AddToCacheSize(long bytes)
    {
        lock (_sizeLock)
        {
            _cacheBytes = Math.Max(0, _cacheBytes + bytes);
        }
    }

    private long MeasureCacheSize() =>
        Directory.GetFiles(_cacheDir, "*.mp3").Sum(f => new FileInfo(f).Length);

    private string GetCachePath(Guid songId) =>
        Path.Combine(_cacheDir, $"{songId}.mp3");

    private static string BuildApiUrl(Guid songId)
    {
        string apiUrl = Environment.GetEnvironmentVariable("LANYARD_SERVER_URL")! + "/api";

        // No credential here: a download sends it as a header, and a streamed URL gets a media
        // token (KioskMediaTokens).
        return $"{apiUrl}/music/audio/{songId}";
    }

    private void UpdateAccessTime(Guid songId)
    {
        _lastAccessed[songId] = DateTime.UtcNow;
        MarkMetadataDirty();
    }

    private void MarkMetadataDirty() => Interlocked.Exchange(ref _metadataDirty, 1);

    private void SaveMetadataIfDirty()
    {
        if (Interlocked.Exchange(ref _metadataDirty, 0) == 1)
        {
            SaveMetadata();
        }
    }

    private void LoadMetadata()
    {
        if (!File.Exists(_metadataFile)) return;

        try
        {
            string json = File.ReadAllText(_metadataFile);
            _lastAccessed = new ConcurrentDictionary<Guid, DateTime>(JsonSerializer.Deserialize<Dictionary<Guid, DateTime>>(json) ?? []);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SongCache: Failed to load metadata, starting fresh");
            _lastAccessed = new();
        }
    }

    private void SaveMetadata()
    {
        try
        {
            // Written to a temp file and moved, so a crash mid-write can't leave half a file.
            string tempFile = _metadataFile + ".tmp";
            File.WriteAllText(tempFile, JsonSerializer.Serialize(new Dictionary<Guid, DateTime>(_lastAccessed)));
            File.Move(tempFile, _metadataFile, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SongCache: Failed to save metadata");
        }
    }

    public Result<IEnumerable<CachedSongDTO>> GetCachedSongs()
    {
        try
        {
            List<CachedSongDTO> cachedSongs = [];

            foreach (string file in Directory.GetFiles(_cacheDir, "*.mp3"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (Guid.TryParse(name, out Guid id))
                {
                    cachedSongs.Add(new CachedSongDTO { Id = id });
                }
            }

            return Result<IEnumerable<CachedSongDTO>>.Ok(cachedSongs);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SongCache: Failed to retrieve cached songs");
            return Result<IEnumerable<CachedSongDTO>>.Fail("Failed to retrieve cached songs");
        }
    }

    public void Dispose()
    {
        _metadataTimer.Dispose();
        SaveMetadataIfDirty();
        _backgroundSlot.Dispose();
        _httpClient.Dispose();
    }
}
