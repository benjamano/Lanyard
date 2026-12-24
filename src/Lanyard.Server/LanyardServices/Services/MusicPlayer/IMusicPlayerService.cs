using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using NAudio.Wave;

namespace Lanyard.Application.Services;

/// <summary>
/// Controls music playback on kiosk clients over SignalR and tracks each client's playback state.
/// Every member is keyed by the kiosk's Client.Id.
/// </summary>
public interface IMusicPlayerService
{
    event Action<Guid, PlaybackState>? OnPlaybackStatusChanged;
    event Action<Guid, Guid?>? OnSongChanged;
    event Action<Guid, bool>? OnShuffleStateChanged;
    event Action<Guid>? OnManualMusicChange;

    /// <summary>
    /// Raised whenever anything a now-playing screen shows changes for a kiosk: play state, song,
    /// playlist, a seek or position jump, volume, shuffle, repeat, the queue, or the kiosk
    /// connecting or dropping off. Not raised for the kiosk's routine once-a-second position
    /// reports - a screen moves the position on itself (see <see cref="MusicNowPlayingSnapshot"/>).
    /// </summary>
    event Action<Guid>? OnNowPlayingChanged;

    MusicNowPlayingSnapshot GetSnapshot(Guid clientId);
    IReadOnlyList<MusicNowPlayingSnapshot> GetSnapshots(IEnumerable<Guid> clientIds);

    PlaybackState GetCurrentPlaybackState(Guid clientId);
    Song? GetCurrentSong(Guid clientId);
    Playlist? GetCurrentPlaylist(Guid clientId);
    bool GetShuffleEnabled(Guid clientId);
    double GetEstimatedPositionSeconds(Guid clientId);
    int GetCurrentVolume(Guid clientId);
    /// <summary>False until the kiosk has reported its volume (or one has been set) since the server started.</summary>
    bool IsVolumeKnown(Guid clientId);
    bool GetCurrentShuffleState(Guid clientId);
    RepeatMode GetCurrentRepeatMode(Guid clientId);
    int GetCurrentSongTime(Guid clientId);
    int GetCurrentSongLength(Guid clientId);

    // State reported by the client itself.
    Task<Result<bool>> SetCurrentPlaylist(Guid clientId, Guid playlistId);
    void UpdatePlaybackState(Guid clientId, PlaybackState state);
    void UpdatePlaybackPosition(Guid clientId, double positionSeconds);
    Task UpdateCurrentSongAsync(Guid clientId, Guid songId);
    Task SetQueue(Guid clientId, List<Guid> songIds, Guid? playlistId);
    Task HandleSongEndedAsync(Guid clientId);
    void ReportVolumeFromClient(Guid clientId, int volume);
    void MarkClientConnected(Guid clientId);
    void MarkClientDisconnected(Guid clientId);

    // Queues a playlist to start when the current song ends; null cancels.
    void SetPendingPlaylist(Guid clientId, Guid? playlistId);
    (Guid PlaylistId, DateTime SinceUtc)? GetPendingPlaylist(Guid clientId);

    // Songs added by hand play, front first, before the playlist carries on from where it was.
    // Picking new music by hand (a playlist, a song, Stop) clears them; the schedule doesn't.

    /// <summary>
    /// What plays after the current song: every added song first (with its place in the added
    /// list), then up to <paramref name="playlistCount"/> songs of the playlist.
    /// </summary>
    IReadOnlyList<MusicUpNextItem> GetUpNext(Guid clientId, int playlistCount);

    /// <summary>
    /// Adds a song to play next (front of the added songs) or at the end of them. When the kiosk
    /// has nothing loaded the song plays straight away instead. Returns its place among the added
    /// songs, from 1, or 0 when it started playing. Only songs from the kiosk's own company.
    /// </summary>
    Task<Result<int>> AddToQueue(Guid clientId, Guid songId, bool playNext);

    /// <summary>
    /// Removes an added song. The song id must still be at that place, so acting on a list that
    /// has just changed can't remove the wrong one.
    /// </summary>
    Result<bool> RemoveFromQueue(Guid clientId, int addedIndex, Guid songId);

    /// <summary>Moves an added song to another place among the added songs (same check as remove).</summary>
    Result<bool> MoveInQueue(Guid clientId, int fromIndex, int toIndex, Guid songId);

    /// <summary>
    /// The name of a playlist from the kiosk's own company - for showing a queued switch on a
    /// screen that has no playlist list of its own. Null when it's gone or another company's.
    /// </summary>
    Task<string?> GetPlaylistNameAsync(Guid clientId, Guid playlistId);

    // Commands sent to the client.
    // Commands that change what plays or how loud take a source; Manual (the default) raises
    // OnManualMusicChange, which the music schedule treats as a change by hand.
    Task<Result<bool>> Play(Guid clientId, MusicCommandSource source = MusicCommandSource.Manual);
    Task<Result<bool>> Play(Guid clientId, Guid playlistId, MusicCommandSource source = MusicCommandSource.Manual);

    /// <summary>
    /// Plays one song. With a playlist the rest of that playlist follows it (in playlist order, or
    /// shuffled); with none the song plays on its own - the All Songs view.
    /// </summary>
    Task<Result<bool>> PlaySong(Guid clientId, Guid songId, Guid? playlistId, MusicCommandSource source = MusicCommandSource.Manual);

    /// <summary>Plays a playlist from the top with shuffle switched on.</summary>
    Task<Result<bool>> ShufflePlay(Guid clientId, Guid playlistId, MusicCommandSource source = MusicCommandSource.Manual);

    Task<Result<bool>> Pause(Guid clientId, MusicCommandSource source = MusicCommandSource.Manual);
    Task<Result<bool>> TogglePlay(Guid clientId, MusicCommandSource source = MusicCommandSource.Manual);
    Task<Result<bool>> Stop(Guid clientId, MusicCommandSource source = MusicCommandSource.Manual);
    Task<Result<bool>> Next(Guid clientId);
    Task<Result<bool>> Previous(Guid clientId);
    Task<Result<bool>> Restart(Guid clientId);

    /// <summary>Restarts the song if it's more than a few seconds in, otherwise goes back one.</summary>
    Task<Result<bool>> RestartOrPrevious(Guid clientId);
    Task<bool> ToggleShuffle(Guid clientId);
    Task<RepeatMode> CycleRepeatMode(Guid clientId);

    /// <summary>Turns shuffle on or off. Does nothing if it's already set that way.</summary>
    Task<bool> SetShuffle(Guid clientId, bool enabled);

    /// <summary>Sets the repeat setting directly.</summary>
    Task<RepeatMode> SetRepeatMode(Guid clientId, RepeatMode mode);

    /// <summary>
    /// True when this playlist is what the kiosk is playing or paused on, so a plain Play would
    /// carry on with it. False after a stop, after a server restart, for a different playlist, and
    /// after the kiosk reconnects until it reports its playback state again (it may have restarted).
    /// </summary>
    bool IsPlaylistLoaded(Guid clientId, Guid playlistId);
    Task<Result<bool>> Seek(Guid clientId, double positionSeconds);
    Task<Result<bool>> GetCachedSongsAsync(Guid clientId);
    Task<Result<bool>> SetVolume(Guid clientId, int volume, MusicCommandSource source = MusicCommandSource.Manual);
}
