using Lanyard.Infrastructure.DTO;
using NAudio.Wave;

public interface IMusicPlayer
{
    event Action<PlaybackState>? PlaybackStateChanged;
    event Action<Guid>? PlayingSongChanged;

    /// <summary>
    /// Raised when a track finishes on its own. The server owns the queue, repeat and shuffle
    /// state, so it decides what plays next — the player only reports that the track ended.
    /// </summary>
    event Action? SongEnded;

    /// <summary>
    /// Raised when a song's file couldn't be opened or decoded. <see cref="SongEnded"/> follows a
    /// few seconds later so the music goes on, unless several in a row failed.
    /// </summary>
    event Action<Guid>? SongFailed;

    Task<Result<bool>> Play();
    Task<Result<bool>> Pause();
    Task<Result<bool>> PlayNext();
    Task<Result<bool>> PlayPrevious();
    Result<bool> Seek(double seconds);
    /// <summary>Replaces the queue and loads its first song. Cancelling abandons the download wait.</summary>
    Task<Result<bool>> LoadPlaylist(Dictionary<Guid, Guid> songList, CancellationToken cancellationToken = default);

    Result<PlaybackState> GetPlaybackStatus();
    Result<Guid> GetCurrentSongId();

    /// <summary>
    /// Where in the song what people are hearing now is, in seconds. Fails when no song
    /// is loaded. Reported to the server so beat-synced features can align
    /// to the real audio clock instead of a wall-clock estimate.
    /// </summary>
    Result<double> GetPositionSeconds();

    Task<Result<bool>> Load(Guid songId, Guid playlistId);

    /// <summary>Load, abandoned (throwing OperationCanceledException) if a newer load replaces it.</summary>
    Task<Result<bool>> Load(Guid songId, Guid playlistId, CancellationToken cancellationToken);
    void Stop(bool notify = true);

    Task<Result<bool>> SetVolumeAsync(int volume);
    Task<Result<int>> GetVolumeAsync();

    /// <summary>What the music is doing now, for a server that may know nothing about this kiosk yet.</summary>
    MusicStatus GetStatus();
}

/// <summary>The song and playlist are Guid.Empty when there isn't one.</summary>
public sealed record MusicStatus(PlaybackState State, List<Guid> Queue, int Volume, Guid SongId, Guid PlaylistId);
