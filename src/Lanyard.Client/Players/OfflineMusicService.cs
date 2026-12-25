using Lanyard.Infrastructure.DTO;
using Lanyard.Shared.Music;
using Microsoft.Extensions.Logging;
using NAudio.Wave;

public interface IOfflineMusicService
{
    /// <summary>
    /// Has the kiosk pick its own songs from the song cache while the server can't pick the next
    /// track. Does nothing if music wasn't playing when the connection dropped, so a quiet venue
    /// stays quiet.
    /// </summary>
    void EnterOfflineMode();

    /// <summary>
    /// Hands track choice back to the server. The current song finishes, and its end is reported
    /// to the server as usual, which then carries on with its own playlist.
    /// </summary>
    void ExitOfflineMode();

    /// <summary>
    /// Raised after either of the above. A song that finished with nothing after it may now have
    /// somebody to follow it: MusicControlHandler asks NextSongChooser and carries that out.
    /// </summary>
    event Action? ChooserChanged;

    /// <summary>
    /// Loads and plays the next saved song. MusicControlHandler runs this on the music command
    /// queue, like every load the server asks for, so two loads can never overlap.
    /// </summary>
    Task PlayNextCachedSongAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The server owns the music queue (repeat, shuffle, what's next), so without it music stops after
/// the current track. While the kiosk is offline this shuffles through the songs already in the
/// song cache instead. Who follows a finished song, and when, is decided by NextSongChooser.
/// </summary>
public class OfflineMusicService : IOfflineMusicService
{
    private readonly ILogger<OfflineMusicService> _logger;
    private readonly IMusicPlayer _musicPlayer;
    private readonly ISongCacheService _songCache;
    private readonly NextSongChooser _nextSong;

    // Filled and emptied on the music command queue, cleared from the connectivity monitor.
    private readonly object _shuffleLock = new();
    private readonly Queue<Guid> _shuffled = new();

    public OfflineMusicService(ILogger<OfflineMusicService> logger, IMusicPlayer musicPlayer, ISongCacheService songCache, NextSongChooser nextSong)
    {
        _logger = logger;
        _musicPlayer = musicPlayer;
        _songCache = songCache;
        _nextSong = nextSong;
    }

    public event Action? ChooserChanged;

    public void EnterOfflineMode()
    {
        Result<PlaybackState> state = _musicPlayer.GetPlaybackStatus();
        bool playing = state.IsSuccess && state.Data == PlaybackState.Playing;

        if (_nextSong.GoOffline(playing))
        {
            _logger.LogInformation("Offline music: shuffling cached songs until the server is back");
        }
        else
        {
            _logger.LogInformation("Offline music: music wasn't playing, staying quiet");
        }

        RaiseChooserChanged();
    }

    public void ExitOfflineMode()
    {
        if (_nextSong.BackOnline())
        {
            _logger.LogInformation("Offline music: handing track choice back to the server");
        }

        lock (_shuffleLock)
        {
            _shuffled.Clear();
        }

        RaiseChooserChanged();
    }

    private void RaiseChooserChanged()
    {
        try
        {
            ChooserChanged?.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Offline music: failed to follow up a song that ended");
        }
    }

    public async Task PlayNextCachedSongAsync(CancellationToken cancellationToken)
    {
        lock (_shuffleLock)
        {
            if (_shuffled.Count == 0)
            {
                Refill(_musicPlayer.GetCurrentSongId().Data);
            }
        }

        // A song can be evicted from the cache between refills; skip any that went.
        while (TryTakeNext(out Guid songId))
        {
            // This waited its turn behind other music commands; the server may be picking again.
            if (!_nextSong.KioskChooses)
            {
                return;
            }

            // Load would otherwise stream a song that isn't cached, which can't work offline.
            bool stillCached = _songCache.GetCachedSongs().Data?.Any(x => x.Id == songId) == true;

            if (!stillCached)
            {
                continue;
            }

            Result<bool> loaded = await _musicPlayer.Load(songId, Guid.Empty, cancellationToken);

            if (!loaded.IsSuccess)
            {
                continue;
            }

            await _musicPlayer.Play();
            _logger.LogInformation("Offline music: playing cached song {SongId}", songId);
            return;
        }

        _logger.LogInformation("Offline music: no cached songs to play");
    }

    private bool TryTakeNext(out Guid songId)
    {
        lock (_shuffleLock)
        {
            return _shuffled.TryDequeue(out songId);
        }
    }

    private void Refill(Guid current)
    {
        List<Guid> songs = [.. (_songCache.GetCachedSongs().Data ?? []).Select(x => x.Id)];

        Random.Shared.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(songs));

        // Don't play the song that just finished straight away again, unless it's the only one.
        foreach (Guid song in songs.Where(x => x != current || songs.Count == 1))
        {
            _shuffled.Enqueue(song);
        }
    }
}
