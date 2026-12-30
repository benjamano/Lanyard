using Lanyard.Infrastructure.DTO;
using Lanyard.Shared.Audio;
using Lanyard.Shared.Music;
using Microsoft.Extensions.Logging;
using NAudio.Wave;
using System.Net.Http;

public class MusicPlayer : IMusicPlayer, IDisposable
{
    private readonly ILogger<MusicPlayer> _logger;
    private readonly ISongCacheService _cacheService;
    private readonly MusicGain _gain;
    private readonly MusicEqualiser _equaliser;

    public event Action<PlaybackState>? PlaybackStateChanged;
    public event Action<Guid>? PlayingSongChanged;
    public event Action? SongEnded;
    public event Action<Guid>? SongFailed;

    // A song that "ends" sooner than this had nothing in it.
    private static readonly TimeSpan _shortestSong = TimeSpan.FromMilliseconds(200);

    private readonly FailedSongs _failedSongs = new();

    // The song the last load found it couldn't open, if it was the file's fault.
    private Guid? _couldNotOpen;

    // The loaded song failed part of the way through, so Play has to load it afresh.
    private volatile bool _loadedSongFailed;

    // A song can still fail after it's paused, if the sound card was waiting for more of it.
    private volatile bool _paused;

    private WaveOutEvent? _player;
    private ReadAheadSampleProvider? _song;
    private PlaybackMonitorSampleProvider? _monitor;

    // The queue the server sent, song -> playlist, in play order. Replaced whole, never edited in
    // place, so the reconnect report and pre-caching can read it from other threads.
    private Dictionary<Guid, Guid> SongAndPlaylistQueue = [];
    private Guid QueueIndex = Guid.Empty;

    // Guards swapping the song, which the position timer reads every second.
    private readonly object _songLock = new();

    public MusicPlayer(ILogger<MusicPlayer> logger, ISongCacheService cacheService, MusicGain gain, MusicEqualiser equaliser)
    {
        _logger = logger;
        _cacheService = cacheService;
        _gain = gain;
        _equaliser = equaliser;

        // Five 60ms buffers instead of NAudio's two of 150ms, so a late refill has 240ms before the
        // music audibly skips, not 150ms. A volume change or duck is still heard within 300ms,
        // which a bigger buffer would make worse; a slow decoder is covered by ReadAheadMusic.
        _player = new WaveOutEvent { DesiredLatency = 300, NumberOfBuffers = 5 };
        _player.PlaybackStopped += OnPlaybackStopped;

        // Volume lives on the samples now (see MusicGain). Older versions set it on the device,
        // and Windows may have kept that level for this app, so put the device back to full.
        _player.Volume = 1f;
    }

    /// <summary>
    /// Fires when the NAudio playback thread exits — either because Stop was called or because
    /// the stream ran out. Without this the server is never told a track finished, so it keeps
    /// reporting Playing and estimating the position past the end of the song.
    /// </summary>
    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        // NAudio calls this on the thread that fed the sound card, which ran at high priority.
        // Windows' audio priority goes first, as giving it back may put the high one back.
        AudioThreadPriority.Restore();
        Thread.CurrentThread.Priority = ThreadPriority.Normal;

        if (e.Exception is not null)
        {
            _logger.LogError(e.Exception, "MusicPlayer: Playback stopped unexpectedly");
        }

        try
        {
            ReadAheadSampleProvider? song = _song;

            // Stop (and the Stop inside Load) lets go of the song before the playback thread
            // gets here, so no song means this was an explicit stop, not a natural end.
            if (song is null)
            {
                _logger.LogInformation("MusicPlayer: Stop was explicit, not treating as track end");
                return;
            }

            // The decoder reaching the end settles it. Otherwise MediaFoundationReader.Length is an
            // estimate and can run slightly longer than what actually gets played for some files
            // (e.g. VBR MP3), so Position rarely reaches it exactly on a natural end. A short
            // tolerance avoids missing genuine track-end events.
            TimeSpan remaining = song.TotalTime - song.Position;
            bool nothingInIt = song.PlayedToTheEnd && song.Position < _shortestSong;

            // Only the song's own fault. With the sound card unplugged, every song would fail.
            if (e.Exception is SongDecodingException || nothingInIt)
            {
                _loadedSongFailed = true;
                _ = FollowFailedSongAsync(QueueIndex, song.Position);
                return;
            }

            if (!song.PlayedToTheEnd && remaining > TimeSpan.FromMilliseconds(750))
            {
                _logger.LogInformation(
                    "MusicPlayer: Playback stopped with {Remaining}ms remaining - not treating as track end",
                    remaining.TotalMilliseconds);
                return;
            }

            _logger.LogInformation("MusicPlayer: Reached end of track {SongId}", QueueIndex);
            TimeSpan played = song.Position;

            // Rewind rather than dispose, so a later Play (or a Seek issued while stopped)
            // starts from a sane position instead of replaying the last moment of the track.
            song.Seek(TimeSpan.Zero);

            UpdateServerPlaybackStatus();

            if (played >= FailedSongs.Heard)
            {
                _failedSongs.MusicHeard();
            }

            if (played < FailedSongs.DefaultWait)
            {
                _ = FollowShortSongAsync(played);
                return;
            }

            SongEnded?.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MusicPlayer: Failed to handle end of playback");
        }
    }

    private async Task FollowShortSongAsync(TimeSpan played)
    {
        try
        {
            if (await _failedSongs.ShortSongEndedAsync(played))
            {
                SongEnded?.Invoke();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MusicPlayer: Failed to carry on after a short song");
        }
    }

    private async Task FollowFailedSongAsync(Guid songId, TimeSpan played)
    {
        try
        {
            // First, so anything pressed from here on counts.
            Task<AfterFailedSong> next = _failedSongs.FailedAsync(played);

            _cacheService.ReplaceSavedCopy(songId);
            SongFailed?.Invoke(songId);

            // Or the server goes on showing it as playing.
            await UpdateServerPlaybackStatus();

            switch (await next)
            {
                case AfterFailedSong.NextSong when !_paused:
                    SongEnded?.Invoke();
                    break;

                case AfterFailedSong.GiveUp:
                    _logger.LogError("MusicPlayer: {Count} songs in a row couldn't be played, so the music has stopped. Press Play to try again", FailedSongs.GiveUpAfter);
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MusicPlayer: Failed to carry on after a song that couldn't be played");
        }
    }

    private ReadAheadSampleProvider Open(Guid songId, string audioSource)
    {
        try
        {
            return new ReadAheadSampleProvider(new MediaFoundationReader(audioSource), _logger);
        }
        catch
        {
            _couldNotOpen = songId;
            _cacheService.ReplaceSavedCopy(songId);
            throw;
        }
    }

    public async Task<Result<bool>> LoadPlaylist(Dictionary<Guid, Guid> songList, CancellationToken cancellationToken = default)
    {
        // An empty playlist has nothing to load; keep whatever is queued now rather than
        // swapping in an empty queue and looking up a song that isn't there.
        if (songList.Count == 0)
        {
            return Result<bool>.Fail("Playlist has no songs");
        }

        SongAndPlaylistQueue = new Dictionary<Guid, Guid>(songList);
        QueueIndex = songList.Keys.FirstOrDefault();

        return await Load(QueueIndex, SongAndPlaylistQueue[QueueIndex], cancellationToken);
    }

    public Task<Result<bool>> Load(Guid songId, Guid playlistId) => Load(songId, playlistId, CancellationToken.None);

    public async Task<Result<bool>> Load(Guid songId, Guid playlistId, CancellationToken cancellationToken)
    {
        try
        {
            Stop(false);
            _couldNotOpen = null;
            _loadedSongFailed = false;

            _cacheService.SetActiveSong(songId);

            string audioSource = await _cacheService.GetAudioSourceAsync(songId, cancellationToken);

            // A newer load arrived while this one was downloading; it decides what plays.
            cancellationToken.ThrowIfCancellationRequested();

            // audioSource may be a direct API URL carrying the client's shared secret in the
            // query string (see SongCacheService.BuildApiUrl) - strip it before logging so the
            // secret never ends up in the client's log file.
            int queryIndex = audioSource.IndexOf('?');
            string logSafeSource = queryIndex >= 0 ? audioSource[..queryIndex] : audioSource;
            _logger.LogInformation("MusicPlayer: Loading audio from {Source}", logSafeSource);

            // Only songs the server queued belong in the queue. A song played offline (no playlist)
            // used to be added too, so the queue grew all day and was sent back on reconnect.
            if (playlistId != Guid.Empty && !SongAndPlaylistQueue.ContainsKey(songId))
            {
                SongAndPlaylistQueue = new Dictionary<Guid, Guid>(SongAndPlaylistQueue) { [songId] = playlistId };
            }

            QueueIndex = songId;

            ReadAheadSampleProvider song = Open(songId, audioSource);

            try
            {
                // Equaliser before the volume, so the headroom it leaves isn't undone by the duck.
                PlaybackMonitorSampleProvider monitor = new(
                    new GainSampleProvider(new EqualiserSampleProvider(song, _equaliser), _gain), () => song.LastWait, _logger);

                lock (_songLock)
                {
                    // Kept only once the sound card has opened, so a later Play knows to load again.
                    _player!.Init(monitor);
                    _song = song;
                    _monitor = monitor;
                }
            }
            catch
            {
                song.Dispose();
                throw;
            }

            return Result<bool>.Ok(true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("MusicPlayer: Load of {SongId} replaced by a newer one", songId);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MusicPlayer: Failed to load song {SongId}", songId);
            return Result<bool>.Fail($"Failed to load audio stream: {ex.Message}");
        }
    }

    public async Task<Result<bool>> Play()
    {
        if (_player == null)
        {
            return Result<bool>.Fail("Player not initialised");
        }

        if (_player.PlaybackState == PlaybackState.Playing)
        {
            return Result<bool>.Ok(true);
        }

        _failedSongs.SomebodyChose();
        _paused = false;

        // Resume from a pause without reloading, otherwise the track restarts from the beginning.
        if (_player.PlaybackState == PlaybackState.Paused && _song != null)
        {
            _logger.LogInformation("MusicPlayer: Resume");
            _monitor?.Resume();
            _player.Play();

            await UpdateServerPlaybackStatus();

            return Result<bool>.Ok(true);
        }

        // Stopped: reuse an already-loaded song so playback picks up from wherever it sits
        // (start of a finished track, or a position the server seeked to while stopped).
        // Reloading here would throw that position away and always restart from zero.
        // One the server added by itself isn't in the queue, so it can't be loaded again here.
        bool queued = SongAndPlaylistQueue.TryGetValue(QueueIndex, out Guid playlistId) && QueueIndex != Guid.Empty;

        if (_song == null || (_loadedSongFailed && queued))
        {
            Result<bool> loadResult = queued
                ? await Load(QueueIndex, playlistId)
                : Result<bool>.Fail("No song loaded.");

            if (!loadResult.IsSuccess)
            {
                if (_couldNotOpen is Guid damaged && damaged == QueueIndex)
                {
                    _ = FollowFailedSongAsync(damaged, TimeSpan.Zero);
                }

                return loadResult;
            }
        }

        _logger.LogInformation("MusicPlayer: Play");
        _monitor?.Start();
        _player.Play();

        await UpdateServerPlaybackStatus();

        if (SongAndPlaylistQueue.Count > 0 && QueueIndex != Guid.Empty)
        {
            await UpdateServerCurrentPlayingSong();

            PreCacheNext();
        }

        return Result<bool>.Ok(true);
    }

    public async Task<Result<bool>> Pause()
    {
        if (_player == null)
        {
            return Result<bool>.Fail("Player not initialised");
        }

        _failedSongs.SomebodyChose();
        _paused = true;

        if (_player.PlaybackState == PlaybackState.Playing)
        {
            _logger.LogInformation("MusicPlayer: Pause");
            _player.Pause();
            _monitor?.Pause();

            await UpdateServerPlaybackStatus();
        }

        return Result<bool>.Ok(true);
    }

    public void Stop(bool notify = true)
    {
        _logger.LogInformation("MusicPlayer: Stop");
        _failedSongs.SomebodyChose();

        _player?.Stop();
        _monitor?.LogPending();

        ReadAheadSampleProvider? song;

        lock (_songLock)
        {
            song = _song;
            _song = null;

            if (song?.Position >= FailedSongs.Heard)
            {
                _failedSongs.MusicHeard();
            }
        }

        // Outside the lock: it may wait a moment for the decoder.
        song?.Dispose();

        // Report after stopping — reading the state first sends the server the outgoing
        // state (Playing), leaving it convinced the track is still running.
        if (notify)
        {
            UpdateServerPlaybackStatus();
        }
    }

    public async Task<Result<bool>> PlayNext()
    {
        try
        {
            if (SongAndPlaylistQueue.Count == 0)
            {
                return Result<bool>.Fail("No songs are loaded.");
            }

            List<Guid> keys = SongAndPlaylistQueue.Keys.ToList();
            int currentIdx = keys.IndexOf(QueueIndex);
            int nextIdx = (currentIdx + 1) % keys.Count;
            Guid nextSongId = keys[nextIdx];
            Guid nextPlaylistId = SongAndPlaylistQueue[nextSongId];

            Result<bool> result = await Load(nextSongId, nextPlaylistId);
            if (!result.IsSuccess)
            {
                return result;
            }

            await Play();

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail(ex.Message);
        }
    }

    public async Task<Result<bool>> PlayPrevious()
    {
        try
        {
            if (SongAndPlaylistQueue.Count == 0)
            {
                return Result<bool>.Fail("No songs are loaded.");
            }

            List<Guid> keys = SongAndPlaylistQueue.Keys.ToList();
            int currentIdx = keys.IndexOf(QueueIndex);
            int prevIdx = currentIdx - 1 < 0 ? keys.Count - 1 : currentIdx - 1;
            Guid prevSongId = keys[prevIdx];
            Guid prevPlaylistId = SongAndPlaylistQueue[prevSongId];

            Result<bool> result = await Load(prevSongId, prevPlaylistId);
            if (!result.IsSuccess)
            {
                return result;
            }

            await Play();

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail(ex.Message);
        }
    }

    public Result<PlaybackState> GetPlaybackStatus()
    {
        try
        {
            PlaybackState state;

            if (_player == null)
            {
                state = PlaybackState.Stopped;

                return Result<PlaybackState>.Fail("Player not initialised");
            }

            state = _player.PlaybackState;

            return Result<PlaybackState>.Ok(state);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MusicPlayer: Failed to get playback status");
            return Result<PlaybackState>.Fail($"Failed to get playback status: {ex.Message}");
        }
    }

    public Result<Guid> GetCurrentSongId()
    {
        try
        {
            if (SongAndPlaylistQueue.Count == 0 || QueueIndex == Guid.Empty || !SongAndPlaylistQueue.ContainsKey(QueueIndex))
            {
                return Result<Guid>.Fail("No current song.");
            }

            return Result<Guid>.Ok(QueueIndex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MusicPlayer: Failed to get current song id");
            return Result<Guid>.Fail($"Failed to get current song id: {ex.Message}");
        }
    }

    public Result<double> GetPositionSeconds()
    {
        try
        {
            lock (_songLock)
            {
                if (_song is null)
                {
                    return Result<double>.Fail("No song loaded.");
                }

                return Result<double>.Ok(_song.HeardPosition(_monitor?.Queued ?? TimeSpan.Zero).TotalSeconds);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MusicPlayer: Failed to get playback position");
            return Result<double>.Fail($"Failed to get playback position: {ex.Message}");
        }
    }

    public Result<bool> Seek(double seconds)
    {
        lock (_songLock)
        {
            if (_song is null)
            {
                return Result<bool>.Fail("No song loaded.");
            }

            double safeSeconds = Math.Max(0, seconds);
            TimeSpan targetTime = TimeSpan.FromSeconds(safeSeconds);

            if (_song.TotalTime > TimeSpan.Zero && targetTime > _song.TotalTime)
            {
                targetTime = _song.TotalTime;
            }

            _song.Seek(targetTime);
            return Result<bool>.Ok(true);
        }
    }

    private void PreCacheNext()
    {
        if (SongAndPlaylistQueue.Count <= 1) return;

        List<Guid> keys = SongAndPlaylistQueue.Keys.ToList();
        int currentIdx = keys.IndexOf(QueueIndex);
        int nextIdx = (currentIdx + 1) % keys.Count;
        _cacheService.PreCacheInBackground(keys[nextIdx]);
    }

    public async Task<Result<bool>> SetVolumeAsync(int volume)
    {
        if (_player == null)
        {
            return Result<bool>.Fail("Player not initialised");
        }

        try
        {
            _gain.SetBaseVolume(volume);

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MusicPlayer: Failed to set volume");

            return Result<bool>.Fail($"Failed to set volume: {ex.Message}");
        }
    }

    public async Task<Result<int>> GetVolumeAsync()
    {
        if (_player == null)
        {
            return Result<int>.Fail("Player not initialised");
        }

        try
        {
            // The volume the server set, not the ducked level, so a clip never moves the slider.
            return Result<int>.Ok(_gain.BaseVolume);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MusicPlayer: Failed to get volume");

            return Result<int>.Fail($"Failed to get volume: {ex.Message}");
        }
    }

    private Task UpdateServerPlaybackStatus()
    {
        PlaybackState state = GetPlaybackStatus().IsSuccess ? GetPlaybackStatus().Data! : PlaybackState.Stopped;

        PlaybackStateChanged?.Invoke(state);

        return Task.CompletedTask;
    }

    private Task UpdateServerCurrentPlayingSong()
    {
        Guid? songId = GetCurrentSongId().IsSuccess ? GetCurrentSongId().Data : null;

        PlayingSongChanged?.Invoke(songId ?? Guid.Empty);

        return Task.CompletedTask;
    }

    public MusicStatus GetStatus()
    {
        // Loads replace both while this runs, so take one copy of each.
        Dictionary<Guid, Guid> queue = SongAndPlaylistQueue;
        Guid songId = QueueIndex;

        bool queued = queue.TryGetValue(songId, out Guid playlistId);

        return new MusicStatus(
            _player?.PlaybackState ?? PlaybackState.Stopped,
            [.. queue.Keys],
            _gain.BaseVolume,
            queued ? songId : Guid.Empty,
            queued ? playlistId : Guid.Empty);
    }

    public void Dispose()
    {
        Stop();
        _player?.Dispose();
    }
}
