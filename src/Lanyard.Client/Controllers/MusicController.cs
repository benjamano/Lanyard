using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using Lanyard.Client.SignalR;
using Lanyard.Infrastructure.DTO;
using NAudio.Wave;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Music;
using Timer = System.Threading.Timer;

namespace Lanyard.Client.Controllers;

public class MusicControlHandler : IDisposable
{
    // The server extrapolates position from wall-clock between reports; one report
    // per second keeps its estimate accurate enough for beat-synced DMX stepping.
    private static readonly TimeSpan _positionReportInterval = TimeSpan.FromSeconds(1);

    private readonly IMusicPlayer _musicPlayer;
    private readonly ISongCacheService _cacheService;
    private readonly NextSongChooser _nextSong;
    private readonly IOfflineMusicService _offlineMusic;
    private readonly ILogger<MusicControlHandler> _logger;
    private readonly Timer _positionReportTimer;
    private HubConnection? _connection;

    // True once the kiosk's status has gone to the server on the current connection. A server
    // that has just restarted doesn't know this kiosk's queue until then, so a "song ended" sent
    // any earlier would be dropped and the music would stay off.
    private volatile bool _serverHasStatus;

    // Load, play, pause and the rest run here, in order, off the connection's thread, so a song
    // that's still downloading doesn't hold up every other message to the kiosk (see
    // MusicCommandQueue).
    private readonly MusicCommandQueue _commands;

    // Guards against overlapping position-report ticks: InvokeAsync waits for a server
    // ack, and the server's default MaximumParallelInvocationsPerClient (1) processes a
    // connection's invocations strictly FIFO. If one tick's InvokeAsync ever takes longer
    // than the 1s timer interval, firing another invocation on top queues up behind it
    // instead of replacing it - the backlog only grows, never drains, until a full
    // reconnect discards the stuck HubConnection. Skipping an overlapping tick instead of
    // queuing it keeps the backlog from ever forming.
    private int _isReportingPosition;

    public MusicControlHandler(
        IMusicPlayer musicPlayer,
        ISongCacheService cacheService,
        NextSongChooser nextSong,
        IOfflineMusicService offlineMusic,
        ISignalRClient signalRClient,
        ILogger<MusicControlHandler> logger)
    {
        _musicPlayer = musicPlayer;
        _cacheService = cacheService;
        _nextSong = nextSong;
        _offlineMusic = offlineMusic;
        _logger = logger;

        _commands = new MusicCommandQueue((name, ex) => _logger.LogError(ex, "Music command {Command} failed", name));
        _commands.Superseded += name => _logger.LogInformation("Music command {Command} skipped: a newer load replaced it", name);

        _musicPlayer.PlaybackStateChanged += OnPlaybackStateChanged;
        _musicPlayer.PlayingSongChanged += OnPlayingSongChanged;
        _musicPlayer.PlayerVolumeChanged += OnPlayerVolumeChanged;
        _musicPlayer.PlaylistChanged += OnPlaylistChanged;
        _musicPlayer.QueueChanged += OnQueueChanged;
        _musicPlayer.SongEnded += OnSongEnded;

        // A song that ended with nothing after it is looked at again whenever somebody might be
        // able to follow it: the kiosk starts or stops picking its own songs, or the server has
        // just been sent this kiosk's status on a new connection.
        _offlineMusic.ChooserChanged += () => FollowUpSongEnd();

        signalRClient.ConnectionStateChanged += connected =>
        {
            if (!connected)
            {
                _serverHasStatus = false;
            }
        };

        signalRClient.StatusSent += () =>
        {
            _serverHasStatus = true;
            FollowUpSongEnd();
        };

        _positionReportTimer = new Timer(_ => TryReportPlaybackPositionOnTick(),
            null, _positionReportInterval, _positionReportInterval);
    }

    private void TryReportPlaybackPositionOnTick()
    {
        if (Interlocked.CompareExchange(ref _isReportingPosition, 1, 0) != 0)
        {
            // Previous tick hasn't completed yet - skip this tick rather than queuing
            // another SignalR invocation behind it.
            return;
        }

        _ = ReportPlaybackPositionAsync(onlyWhilePlaying: true).ContinueWith(t =>
        {
            if (t.IsFaulted)
            {
                _logger.LogDebug(t.Exception, "Position report tick faulted");
            }

            Interlocked.Exchange(ref _isReportingPosition, 0);
        }, TaskScheduler.Default);
    }

    public void Dispose()
    {
        _positionReportTimer.Dispose();
        _commands.DisposeAsync().AsTask().GetAwaiter().GetResult();
        GC.SuppressFinalize(this);
    }

    public void Register(HubConnection connection)
    {
        _connection = connection;

        connection.On<ClientMusicSettingsDTO>("ReceiveMusicSettings", settings =>
        {
            _logger.LogInformation("Received music settings: cache limit {CacheLimitMb}MB", settings.CacheLimitMb);
            _cacheService.UpdateCacheLimit(settings.CacheLimitMb);
        });

        connection.On("Load", (Guid songId, Guid playlistId) =>
        {
            _logger.LogInformation("Received LOAD command for song {SongId} in playlist {PlaylistId}", songId, playlistId);
            _commands.EnqueueLoad("Load", ct => LoadAsync(songId, playlistId, ct));
        });

        async Task LoadAsync(Guid songId, Guid playlistId, CancellationToken ct)
        {
            Result<bool> result = await _musicPlayer.Load(songId, playlistId, ct);

            if (result.IsSuccess)
            {
                _logger.LogInformation("Song loaded successfully: {SongId}", songId);
            }
            else
            {
                _logger.LogError("Failed to load song {SongId}: {Error}", songId, result.Error);
            }
        }

        connection.On("Play", () =>
        {
            _logger.LogInformation("Received PLAY command");
            _commands.Enqueue("Play", _ => PlayAsync());
        });

        async Task PlayAsync()
        {
            Result<bool> result = await _musicPlayer.Play();

            if (result.IsSuccess)
            {
                _logger.LogInformation("Playback started successfully");

                // Re-anchor the server's position estimate immediately on resume
                // instead of waiting for the next periodic report.
                await ReportPlaybackPositionAsync(onlyWhilePlaying: false);
            }
            else
            {
                _logger.LogError("Failed to start playback: {Error}", result.Error);
            }
        }

        connection.On("Pause", () =>
        {
            _logger.LogInformation("Received PAUSE command");
            _commands.Enqueue("Pause", _ => PauseAsync());
        });

        async Task PauseAsync()
        {
            Result<bool> result = await _musicPlayer.Pause();

            if (result.IsSuccess)
            {
                _logger.LogInformation("Playback paused successfully");
            }
            else
            {
                _logger.LogError("Failed to pause playback: {Error}", result.Error);
            }
        }

        connection.On("Stop", () =>
        {
            _logger.LogInformation("Received STOP command");

            // A song that finished before this mustn't bring the music back.
            _nextSong.StoppedOnPurpose();

            _commands.Enqueue("Stop", _ =>
            {
                _musicPlayer.Stop();
                return Task.CompletedTask;
            });
        });

        connection.On("LoadPlaylist", (Dictionary<Guid, Guid> songList) =>
        {
            _logger.LogInformation("Received LOADPLAYLIST command");
            _commands.EnqueueLoad("LoadPlaylist", ct => LoadPlaylistAsync(songList, ct));
        });

        async Task LoadPlaylistAsync(Dictionary<Guid, Guid> songList, CancellationToken ct)
        {
            try
            {
                Result<bool> result = await _musicPlayer.LoadPlaylist(songList, ct);

                if (result.IsSuccess)
                {
                    _logger.LogInformation("Playlist loaded successfully");
                }
                else
                {
                    _logger.LogError("Failed to load playlist: {Error}", result.Error);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Failed to load playlist");
            }
        }

        connection.On("PlayNext", () =>
        {
            _logger.LogInformation("Received PLAYNEXT command");
            _commands.EnqueueLoad("PlayNext", _ => PlayNextAsync());
        });

        async Task PlayNextAsync()
        {
            Result<bool> result = await _musicPlayer.PlayNext();

            if (result.IsSuccess)
            {
                _logger.LogInformation("Played next song successfully");
            }
            else
            {
                _logger.LogError("Failed to play next song: {Error}", result.Error);
            }
        }

        connection.On("PlayPrevious", () =>
        {
            _logger.LogInformation("Received PLAYPREVIOUS command");
            _commands.EnqueueLoad("PlayPrevious", _ => PlayPreviousAsync());
        });

        async Task PlayPreviousAsync()
        {
            Result<bool> result = await _musicPlayer.PlayPrevious();

            if (result.IsSuccess)
            {
                _logger.LogInformation("Played previous song successfully");
            }
            else
            {
                _logger.LogError("Failed to play previous song: {Error}", result.Error);
            }
        }

        connection.On("Seek", (double seconds) =>
        {
            _logger.LogInformation("Received SEEK command to {Seconds}", seconds);
            _commands.Enqueue("Seek", _ => SeekAsync(seconds));
        });

        async Task SeekAsync(double seconds)
        {
            Result<bool> result = _musicPlayer.Seek(seconds);

            if (result.IsSuccess)
            {
                _logger.LogInformation("Seek command applied");

                // Re-anchor the server's position estimate immediately after the jump.
                await ReportPlaybackPositionAsync(onlyWhilePlaying: false);
            }
            else
            {
                _logger.LogError("Failed to seek: {Error}", result.Error);
            }
        }

        connection.On("GetCachedSongs", async () =>
        {
            _logger.LogInformation("Received GETCACHEDSONGS command");
            Result<IEnumerable<CachedSongDTO>> result = _cacheService.GetCachedSongs();

            if (result.IsSuccess && result.Data != null)
            {
                _logger.LogInformation("Cached songs retrieved successfully, count: {Count}", result.Data.Count());
                await connection.InvokeAsync("ReceiveCachedSongs", Result<IEnumerable<CachedSongDTO>>.Ok(result.Data));
            }
            else
            {
                _logger.LogError("Failed to retrieve cached songs: {Error}", result.Error);
                await connection.InvokeAsync("ReceiveCachedSongs", Result<IEnumerable<CachedSongDTO>>.Fail(result.Error ?? "Unknown error"));
            }
        });

        connection.On("SetVolume", async (int volume) =>
        {
            _logger.LogInformation("Received SETVOLUME command: {Volume}", volume);
            Result<bool> result = await _musicPlayer.SetVolumeAsync(volume);

            if (result.IsSuccess)
            {
                _logger.LogInformation("Volume set successfully");
            }
            else
            {
                _logger.LogError("Failed to set volume: {Error}", result.Error);
            }
        });
    }

    /// <summary>
    /// Sends playback state changes to the server via SignalR.
    /// Called when the music player's state changes.
    /// </summary>
    private async void OnPlaybackStateChanged(PlaybackState state)
    {
        if (state == PlaybackState.Playing)
        {
            _nextSong.SongStarted();
        }

        if (_connection == null || _connection.State != HubConnectionState.Connected)
        {
            _logger.LogWarning("Cannot send playback state - connection not established");
            return;
        }

        try
        {
            _logger.LogInformation("Sending playback state change: {State}", state);
            await _connection.InvokeAsync("PlaybackStateChanged", state);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send playback state to server");
        }
    }

    /// <summary>
    /// A track finished on its own. Normally the server is told, so it can apply repeat/shuffle
    /// and start whatever comes next; while the kiosk is offline one of its saved songs follows
    /// instead. NextSongChooser decides which, and remembers the song until something follows it.
    /// </summary>
    private void OnSongEnded()
    {
        _nextSong.SongEnded();

        if (FollowUpSongEnd() == NextSongAction.Nothing)
        {
            _logger.LogWarning("Cannot send song ended - connection not established. It will be sent when the server is back, unless the kiosk goes offline and plays its saved songs first");
        }
    }

    private NextSongAction FollowUpSongEnd()
    {
        HubConnection? connection = _connection;
        bool canTellServer = _serverHasStatus && connection is { State: HubConnectionState.Connected };

        return FollowUpSongEnd(connection, canTellServer);
    }

    private NextSongAction FollowUpSongEnd(HubConnection? connection, bool canTellServer)
    {
        NextSongAction action = _nextSong.Next(canTellServer);

        if (action == NextSongAction.TellServer)
        {
            _ = TellServerSongEndedAsync(connection!);
        }
        else if (action == NextSongAction.PlaySavedSong)
        {
            // On the queue like every other load, so it can't overlap one the server asks for.
            _commands.EnqueueLoad("PlaySavedSong", _offlineMusic.PlayNextCachedSongAsync);
        }

        return action;
    }

    private async Task TellServerSongEndedAsync(HubConnection connection)
    {
        try
        {
            _logger.LogInformation("Sending song ended");
            await connection.InvokeAsync("SongEnded");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send song ended to server");
            _nextSong.ServerNotTold();

            // The kiosk may have gone offline while this was failing, in which case a saved song
            // follows. The server isn't tried again until the next connection.
            FollowUpSongEnd(connection, canTellServer: false);
            return;
        }

        _nextSong.ServerTold();

        // A song that ended while that report was on its way needs one of its own.
        FollowUpSongEnd();
    }

    private async void OnPlayingSongChanged(Guid songId)
    {
        if (_connection == null || _connection.State != HubConnectionState.Connected)
        {
            _logger.LogWarning("Cannot send playback state - connection not established");
            return;
        }

        try
        {
            _logger.LogInformation("Sending playing song change: {songId}", songId);
            await _connection.InvokeAsync("CurrentPlayingSongChanged", songId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send playing song change to server");
        }
    }

    private async void OnPlayerVolumeChanged(int volume)
    {
        if (_connection == null || _connection.State != HubConnectionState.Connected)
        {
            _logger.LogWarning("Cannot send player volume change - connection not established");
            return;
        }

        try
        {
            _logger.LogInformation("Sending player volume change: {Volume}", volume);
            await _connection.InvokeAsync("PlayerVolumeChanged", volume);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send player volume change to server");
        }
    }

    private async void OnPlaylistChanged(Guid playlistId)
    {
        if (_connection == null || _connection.State != HubConnectionState.Connected)
        {
            _logger.LogWarning("Cannot send playlist change - connection not established");
            return;
        }

        try
        {
            _logger.LogInformation("Sending playlist change: {PlaylistId}", playlistId);
            await _connection.InvokeAsync("PlaylistChanged", playlistId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send playlist change to server");
        }
    }

    /// <summary>
    /// Reports the reader's ground-truth position so the server can anchor its
    /// wall-clock estimate. Runs every second while playing (via the timer) and
    /// immediately after Play/Seek (with <paramref name="onlyWhilePlaying"/> false).
    /// </summary>
    private async Task ReportPlaybackPositionAsync(bool onlyWhilePlaying)
    {
        HubConnection? connection = _connection;

        if (connection == null || connection.State != HubConnectionState.Connected)
        {
            return;
        }

        try
        {
            if (onlyWhilePlaying)
            {
                Result<PlaybackState> statusResult = _musicPlayer.GetPlaybackStatus();

                if (!statusResult.IsSuccess || statusResult.Data != PlaybackState.Playing)
                {
                    return;
                }
            }

            Result<double> positionResult = _musicPlayer.GetPositionSeconds();

            if (!positionResult.IsSuccess)
            {
                return;
            }

            await connection.InvokeAsync("PlaybackPositionChanged", positionResult.Data);
        }
        catch (Exception ex)
        {
            // Position reports are periodic; the next one covers a transient failure.
            _logger.LogDebug(ex, "Failed to send playback position to server");
        }
    }

    private async void OnQueueChanged(List<Guid>? songIds)
    {
        if (_connection == null || _connection.State != HubConnectionState.Connected)
        {
            _logger.LogWarning("Cannot send queue change - connection not established");
            return;
        }

        try
        {
            _logger.LogInformation("Sending queue change: {SongIds}", songIds != null ? string.Join(", ", songIds) : "null");
            await _connection.InvokeAsync("QueueChanged", songIds);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send queue change to server");
        }
    }
}
