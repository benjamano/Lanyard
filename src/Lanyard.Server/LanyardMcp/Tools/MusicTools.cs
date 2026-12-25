using System.ComponentModel;
using Lanyard.Application.Services;
using Lanyard.Application.Services.MusicScheduling;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Audio;
using Lanyard.Shared.DTO;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record MusicKioskInfo(Guid KioskId, string Kiosk, int? LocationId, bool Online, string State, string? Song, string? Playlist, int? Volume);

public record MusicKioskList(List<MusicKioskInfo> Kiosks);

public record MusicSongInfo(Guid SongId, string Name, string Album, int Seconds);

public record MusicQueuedSong(Guid SongId, string Name, string Album, int Seconds, int? QueuePlace);

public record MusicEqualiserInfo(int Bass, int Mid, int Treble, string? Preset, string Status);

public record MusicScheduleStatusInfo(string? PartOfDay, bool MusicOff, string? NextChange, string? ChangedByHandUntil);

public record MusicPlayerInfo(
    Guid KioskId, string Kiosk, int? LocationId, bool Online, string State, MusicSongInfo? Song, int PositionSeconds, double? Bpm,
    Guid? PlaylistId, string? Playlist, string? PlaylistAfterThisSong, int? Volume, bool Shuffle, string Repeat,
    MusicEqualiserInfo? Equaliser, MusicScheduleStatusInfo? Schedule, List<MusicQueuedSong> UpNext);

public record MusicQueueResult(int Place, bool PlayingNow, MusicPlayerInfo Player);

public record MusicSavedSong(Guid SongId, string? Name);

public record MusicSavedSongs(Guid KioskId, int Total, List<MusicSavedSong> Songs);

public enum MusicAction
{
    Pause,
    Next,
    Previous,
    Restart
}

// The same roles as the Music page, which lists every kiosk in the company. The player itself checks
// nothing and sees every company, so every kiosk, playlist and song is looked up here first.
[McpServerToolType]
[Authorize(Roles = MusicRoles.Use)]
public class MusicTools(
    IMusicPlayerService player, IMusicService library, IPlaylistService playlists, IBeatClockService beats, IClientService clients, IMusicScheduleEngine schedule)
{
    private const int UpNextCount = 20;
    private const int MaxSavedSongs = 200;
    private static readonly TimeSpan SavedSongsTimeout = TimeSpan.FromSeconds(10);

    [McpServerTool(Name = "lanyard_music_kiosks", Title = "Kiosks and their music", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Every kiosk that can play music, and what each is playing. Music comes out of the kiosk's speakers in the venue.")]
    public async Task<MusicKioskList> KiosksAsync()
    {
        IReadOnlyList<MusicKiosk> kiosks = AgentCaller.Unwrap(await library.GetKiosksAsync());
        Dictionary<Guid, MusicNowPlayingSnapshot> snapshots = player.GetSnapshots(kiosks.Select(x => x.Id)).ToDictionary(x => x.ClientId);

        return new MusicKioskList([.. kiosks.Select(x =>
        {
            MusicNowPlayingSnapshot now = snapshots[x.Id];

            return new MusicKioskInfo(x.Id, x.Name, x.LocationId, now.IsConnected, now.State.ToString(), now.Song?.Name, now.PlaylistName, Volume(now));
        })]);
    }

    [McpServerTool(Name = "lanyard_music_get", Title = "What a kiosk is playing", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("One kiosk's music: the song, playlist, volume, equaliser, what's up next, and where it is in the music schedule. "
        + "A song with a queuePlace was added by hand; the rest come from the playlist.")]
    public async Task<MusicPlayerInfo> GetAsync(Guid kioskId) => await DescribeAsync(await LoadKioskAsync(kioskId));

    [McpServerTool(Name = "lanyard_music_play", Title = "Play music", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Plays music out loud in the venue, on one kiosk, straight away. Give a playlist to play it from the top, a playlist and a song to start "
        + "there, or just a song to play it on its own. Give neither to carry on with what is paused. New music replaces what's playing and clears songs "
        + "added by hand; to leave the current song alone use lanyard_music_queue_add. It holds the music schedule off until its next part of the day. "
        + "The state can take a second or two to change.")]
    public async Task<MusicPlayerInfo> PlayAsync(
        Guid kioskId,
        Guid? playlistId = null,
        Guid? songId = null,
        [Description("Shuffle the playlist. Only for playing a whole playlist.")] bool shuffle = false)
    {
        MusicKiosk kiosk = await LoadOnlineKioskAsync(kioskId);

        if (shuffle && (playlistId is null || songId is not null))
        {
            throw new McpException("shuffle is for playing a whole playlist. Use lanyard_music_set to change it for what's playing now.");
        }

        if (playlistId is Guid playlist)
        {
            await RequirePlaylistAsync(playlist);
        }

        if (songId is Guid song)
        {
            await RequireSongAsync(song);
            AgentCaller.Unwrap(await player.PlaySong(kioskId, song, playlistId));
        }
        else if (playlistId is Guid whole)
        {
            if (shuffle)
            {
                AgentCaller.Unwrap(await player.ShufflePlay(kioskId, whole));
            }
            else
            {
                // As the page's Play button: in order, from the top.
                await player.SetShuffle(kioskId, false);
                AgentCaller.Unwrap(await player.Play(kioskId, whole));
            }
        }
        else
        {
            // The kiosk would ignore it, and the schedule would still be held off.
            if (player.GetSnapshot(kioskId).Song is null)
            {
                throw new McpException("This kiosk has nothing to carry on with. Give a playlistId or a songId.");
            }

            AgentCaller.Unwrap(await player.Play(kioskId));
        }

        return await DescribeAfterManualChangeAsync(kiosk);
    }

    [McpServerTool(Name = "lanyard_music_control", Title = "Pause or skip music", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Pauses the music on a kiosk, or moves between songs. Next, Previous and Restart play out loud in the venue, even if the music was paused. "
        + "Pausing holds the music schedule off until its next part of the day. Carry on with lanyard_music_play.")]
    public async Task<MusicPlayerInfo> ControlAsync(Guid kioskId, [Description("Pause, Next, Previous, or Restart (the song from its start)")] string action)
    {
        MusicAction wanted = AgentCaller.ParseEnum<MusicAction>(action, nameof(action));
        MusicKiosk kiosk = await LoadOnlineKioskAsync(kioskId);

        AgentCaller.Unwrap(wanted switch
        {
            MusicAction.Next => await player.Next(kioskId),
            MusicAction.Previous => await player.Previous(kioskId),
            MusicAction.Restart => await player.Restart(kioskId),
            _ => await player.Pause(kioskId)
        });

        // Skipping isn't a change by hand: the schedule's own music carries on.
        return wanted == MusicAction.Pause ? await DescribeAfterManualChangeAsync(kiosk) : await DescribeAsync(kiosk);
    }

    [McpServerTool(Name = "lanyard_music_set", Title = "Volume, shuffle, repeat and equaliser", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes how a kiosk plays: volume, shuffle, repeat, the position in the song, and the equaliser. Only what you pass is changed, and it is heard "
        + "in the venue straight away. Changing the volume holds the music schedule off until its next part of the day. The equaliser is remembered by the kiosk.")]
    public async Task<MusicPlayerInfo> SetAsync(
        Guid kioskId,
        [Description("0 to 100")] int? volume = null,
        bool? shuffle = null,
        [Description("Off, All (the playlist) or One (this song)")] string? repeat = null,
        [Description("Jump to this many seconds into the song.")] int? positionSeconds = null,
        [Description("Flat, Bass Boost, Vocal, Treble Boost or Warm")] string? equaliserPreset = null,
        [Description("-12 to 12 dB")] int? bass = null,
        [Description("-12 to 12 dB")] int? mid = null,
        [Description("-12 to 12 dB")] int? treble = null)
    {
        // Everything is checked before anything is changed.
        if (volume is < 0 or > 100)
        {
            throw new McpException("volume must be from 0 to 100.");
        }

        if (new[] { bass, mid, treble }.Any(x => x is < MusicEqualiserSettings.MinDb or > MusicEqualiserSettings.MaxDb))
        {
            throw new McpException($"bass, mid and treble must be from {MusicEqualiserSettings.MinDb} to {MusicEqualiserSettings.MaxDb}.");
        }

        RepeatMode? repeatMode = repeat is null ? null : AgentCaller.ParseEnum<RepeatMode>(repeat, nameof(repeat));
        MusicEqualiserSettings? preset = equaliserPreset is null ? null : FindPreset(equaliserPreset);
        MusicKiosk kiosk = await LoadOnlineKioskAsync(kioskId);

        if (positionSeconds is int position)
        {
            if (player.GetSnapshot(kioskId).Song is not MusicTrackInfo song)
            {
                throw new McpException("Nothing is playing on this kiosk.");
            }

            if (position < 0 || (song.DurationSeconds > 0 && position > song.DurationSeconds))
            {
                throw new McpException($"That song is {Seconds(song.DurationSeconds)} seconds long.");
            }

            AgentCaller.Unwrap(await player.Seek(kioskId, position));
        }

        if (preset is not null || bass is not null || mid is not null || treble is not null)
        {
            MusicEqualiserSettings from = preset ?? AgentCaller.Unwrap(await clients.GetClientEqualiserAsync(kioskId)).Settings;
            AgentCaller.Unwrap(await clients.SetClientEqualiserAsync(kioskId, new MusicEqualiserSettings(bass ?? from.BassDb, mid ?? from.MidDb, treble ?? from.TrebleDb)));
        }

        if (shuffle is bool shuffled)
        {
            await player.SetShuffle(kioskId, shuffled);
        }

        if (repeatMode is RepeatMode mode)
        {
            await player.SetRepeatMode(kioskId, mode);
        }

        if (volume is int level)
        {
            AgentCaller.Unwrap(await player.SetVolume(kioskId, level));

            return await DescribeAfterManualChangeAsync(kiosk);
        }

        return await DescribeAsync(kiosk);
    }

    [McpServerTool(Name = "lanyard_music_queue_add", Title = "Add a song to the queue", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds a song to play on a kiosk after the current one, before its playlist carries on. If the kiosk has nothing loaded, the song plays out loud straight away.")]
    public async Task<MusicQueueResult> QueueAddAsync(
        Guid kioskId,
        Guid songId,
        [Description("true to play it before songs already added, false to put it after them.")] bool playNext = false)
    {
        MusicKiosk kiosk = await LoadOnlineKioskAsync(kioskId);
        await RequireSongAsync(songId);
        int place = AgentCaller.Unwrap(await player.AddToQueue(kioskId, songId, playNext));

        return new MusicQueueResult(place, place == 0, await DescribeAsync(kiosk));
    }

    [McpServerTool(Name = "lanyard_music_queue_change", Title = "Move or remove a queued song", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Moves a song that was added by hand to another place in the queue, or takes it out. Get the places from lanyard_music_get first.")]
    public async Task<MusicPlayerInfo> QueueChangeAsync(
        Guid kioskId,
        Guid songId,
        [Description("The song's queuePlace now.")] int queuePlace,
        [Description("Its new place, 1 being next. Leave out to take the song out of the queue.")] int? moveTo = null)
    {
        MusicKiosk kiosk = await LoadOnlineKioskAsync(kioskId);

        AgentCaller.Unwrap(moveTo is int target
            ? player.MoveInQueue(kioskId, queuePlace - 1, target - 1, songId)
            : player.RemoveFromQueue(kioskId, queuePlace - 1, songId));

        return await DescribeAsync(kiosk);
    }

    [McpServerTool(Name = "lanyard_music_resume_schedule", Title = "Go back to the music schedule", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Puts a kiosk whose music was changed by hand straight back on its location's music schedule. This can start, change or pause what is playing out loud.")]
    public async Task<MusicPlayerInfo> ResumeScheduleAsync(Guid kioskId)
    {
        MusicKiosk kiosk = await LoadOnlineKioskAsync(kioskId);

        Result<MusicScheduleKioskStatus?> status = await schedule.GetStatusAsync(kioskId);

        if (!status.IsSuccess)
        {
            throw new McpException(status.Error ?? "Couldn't read the music schedule.");
        }

        if (status.Data is null)
        {
            throw new McpException($"{kiosk.Name} doesn't follow a music schedule that's switched on.");
        }

        AgentCaller.Unwrap(await schedule.ResumeScheduleAsync(kioskId));

        return await DescribeAsync(kiosk);
    }

    // On the kiosk's own settings page, which is for Admins.
    [McpServerTool(Name = "lanyard_music_saved_songs", Title = "Songs saved on a kiosk", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Authorize(Roles = "Admin")]
    [Description("Asks a kiosk which songs it has saved to play without a connection. The kiosk has to be online. Shows up to 200.")]
    public async Task<MusicSavedSongs> SavedSongsAsync(Guid kioskId, SignalRProjectionControlHubEvents hubEvents, CancellationToken cancellationToken)
    {
        await LoadOnlineKioskAsync(kioskId);

        TaskCompletionSource<Result<IEnumerable<CachedSongDTO>>> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        void Receive(Guid clientId, Result<IEnumerable<CachedSongDTO>> result)
        {
            if (clientId == kioskId)
            {
                answer.TrySetResult(result);
            }
        }

        hubEvents.OnReceiveCachedSongs += Receive;

        try
        {
            AgentCaller.Unwrap(await player.GetCachedSongsAsync(kioskId));
            List<CachedSongDTO> songs = [.. AgentCaller.Unwrap(await answer.Task.WaitAsync(SavedSongsTimeout, cancellationToken))];

            return new MusicSavedSongs(kioskId, songs.Count, [.. songs.OrderBy(x => x.Name).Take(MaxSavedSongs).Select(x => new MusicSavedSong(x.Id, x.Name))]);
        }
        catch (TimeoutException)
        {
            throw new McpException("The kiosk didn't answer. Try again.");
        }
        finally
        {
            hubEvents.OnReceiveCachedSongs -= Receive;
        }
    }

    private async Task<MusicKiosk> LoadKioskAsync(Guid kioskId) =>
        AgentCaller.Unwrap(await library.GetKiosksAsync()).FirstOrDefault(x => x.Id == kioskId)
        ?? throw new McpException("There's no such kiosk. Call lanyard_music_kiosks to see them.");

    private async Task<MusicKiosk> LoadOnlineKioskAsync(Guid kioskId)
    {
        MusicKiosk kiosk = await LoadKioskAsync(kioskId);

        return player.GetSnapshot(kioskId).IsConnected ? kiosk : throw new McpException($"{kiosk.Name} is offline, so its music can't be changed right now.");
    }

    private async Task RequirePlaylistAsync(Guid playlistId)
    {
        PlaylistOverview playlist = AgentCaller.Unwrap(await playlists.GetPlaylistOverviewsAsync()).FirstOrDefault(x => x.Id == playlistId)
            ?? throw new McpException("There's no such playlist. Call lanyard_playlists_list to see them.");

        if (playlist.SongCount == 0)
        {
            throw new McpException("This playlist has no songs to play.");
        }
    }

    private async Task RequireSongAsync(Guid songId)
    {
        if (!AgentCaller.Unwrap(await library.GetSongAsync(songId)).IsActive)
        {
            throw new McpException("That song is no longer in the library.");
        }
    }

    // The schedule notes a change by hand in the background. Waiting for it here means the answer says
    // the schedule is held off; writing it twice changes nothing.
    private async Task<MusicPlayerInfo> DescribeAfterManualChangeAsync(MusicKiosk kiosk)
    {
        await schedule.RecordManualChangeAsync(kiosk.Id);

        return await DescribeAsync(kiosk);
    }

    private async Task<MusicPlayerInfo> DescribeAsync(MusicKiosk kiosk)
    {
        MusicNowPlayingSnapshot now = player.GetSnapshot(kiosk.Id);
        SongBeatDetails? beat = await beats.GetBeatInfoAsync(kiosk.Id);
        Result<ClientEqualiserStateDTO> equaliser = await clients.GetClientEqualiserAsync(kiosk.Id);
        Result<MusicScheduleKioskStatus?> status = await schedule.GetStatusAsync(kiosk.Id);

        return new MusicPlayerInfo(
            kiosk.Id, kiosk.Name, kiosk.LocationId, now.IsConnected, now.State.ToString(),
            now.Song is MusicTrackInfo song ? new MusicSongInfo(song.Id, song.Name, song.AlbumName, Seconds(song.DurationSeconds)) : null,
            Seconds(now.PositionSeconds), beat?.Bpm, now.PlaylistId, now.PlaylistName,
            now.PendingPlaylistId is Guid pending ? await player.GetPlaylistNameAsync(kiosk.Id, pending) : null,
            Volume(now), now.IsShuffleEnabled, now.RepeatMode.ToString(),
            equaliser.Data is ClientEqualiserStateDTO eq ? new MusicEqualiserInfo(eq.Settings.BassDb, eq.Settings.MidDb, eq.Settings.TrebleDb, eq.Settings.MatchingPreset?.Name, eq.Status.ToString()) : null,
            status.Data is MusicScheduleKioskStatus s ? new MusicScheduleStatusInfo(s.DaypartName, s.IsMusicOff, VenueTime(s.NextChangeUtc), VenueTime(s.OverrideUntilUtc)) : null,
            [.. player.GetUpNext(kiosk.Id, UpNextCount).Select(x => new MusicQueuedSong(x.Song.Id, x.Song.Name, x.Song.AlbumName, Seconds(x.Song.DurationSeconds), x.AddedIndex + 1))]);
    }

    private static MusicEqualiserSettings FindPreset(string name) =>
        MusicEqualiserSettings.Presets.FirstOrDefault(x => string.Equals(x.Name, name.Trim(), StringComparison.OrdinalIgnoreCase))?.Settings
        ?? throw new McpException($"equaliserPreset must be one of: {string.Join(", ", MusicEqualiserSettings.Presets.Select(x => x.Name))}.");

    private static int? Volume(MusicNowPlayingSnapshot now) => now.IsVolumeKnown ? now.Volume : null;

    private static int Seconds(double seconds) => (int)Math.Round(seconds);

    private static string? VenueTime(DateTime? utc) => utc is DateTime value ? RotaTime.ToVenueLocal(value).ToString("yyyy-MM-dd HH:mm") : null;
}
