using System.ComponentModel;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record PlaylistInfo(Guid PlaylistId, string Name, string? Description, int SongCount, int TotalMinutes);

public record PlaylistList(List<PlaylistInfo> Playlists);

public record PlaylistSongInfo(int Position, Guid SongId, string Name, string Album, int Seconds);

public record PlaylistDetails(PlaylistInfo Playlist, int Skipped, List<PlaylistSongInfo> Songs, bool More);

public record SongSearchResult(int Total, int Skipped, List<MusicSongInfo> Songs, bool More);

public record SongProblem(Guid SongId, string Problem);

public record PlaylistAddResult(PlaylistInfo Playlist, List<Guid> Added, List<Guid> AlreadyThere, List<SongProblem> NotAdded);

// The Music page's library half: anyone on the page can look, and only MusicRoles.ManagePlaylists can
// change a playlist. Playlists and songs belong to the company; a playlist's song rows don't say so
// themselves, so the playlist is looked up first.
[McpServerToolType]
[Authorize(Roles = MusicRoles.Use)]
public class PlaylistTools(IPlaylistService playlists, IMusicService library, IShowCueService showCues)
{
    private const int MaxSongs = 200;
    private const int MaxAdded = 100;

    [McpServerTool(Name = "lanyard_songs_search", Title = "Search the music library", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Songs in the music library by name, up to 200 at a time. Songs are added by uploading them to Files.")]
    public async Task<SongSearchResult> SearchAsync(
        [Description("Part of a song or album name. Leave out for every song.")] string? search = null,
        [Description("Only songs in this playlist.")] Guid? playlistId = null,
        int skip = 0,
        [Description("1 to 200")] int take = 50)
    {
        if (playlistId is Guid playlist)
        {
            await LoadAsync(playlist);
        }

        skip = Math.Max(0, skip);
        PagedResult<LibrarySong> page = AgentCaller.Unwrap(await library.SearchSongsAsync(new MusicSongQuery(search, skip, Math.Clamp(take, 1, MaxSongs), playlistId)));

        return new SongSearchResult(
            page.Total, skip, [.. page.Items.Select(x => new MusicSongInfo(x.Id, x.Name, x.AlbumName, (int)Math.Round(x.DurationSeconds)))], skip + page.Items.Count < page.Total);
    }

    [McpServerTool(Name = "lanyard_playlists_list", Title = "List playlists", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Every playlist, with how many songs it has and how long it lasts. Play one with lanyard_music_play.")]
    public async Task<PlaylistList> ListAsync() => new([.. AgentCaller.Unwrap(await playlists.GetPlaylistOverviewsAsync()).Select(Describe)]);

    [McpServerTool(Name = "lanyard_playlists_get", Title = "Get a playlist", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("One playlist and its songs in order, up to 200 at a time.")]
    public async Task<PlaylistDetails> GetAsync(Guid playlistId, [Description("Songs to skip, to see the rest of a long playlist.")] int skip = 0)
    {
        PlaylistOverview playlist = await LoadAsync(playlistId);
        IReadOnlyList<PlaylistTrack> tracks = AgentCaller.Unwrap(await playlists.GetPlaylistTracksAsync(playlistId));
        skip = Math.Max(0, skip);

        // Numbered as listed: the stored positions can have gaps.
        List<PlaylistSongInfo> songs =
        [
            .. tracks.Select((x, i) => new PlaylistSongInfo(i + 1, x.SongId, x.Name, x.AlbumName, (int)Math.Round(x.DurationSeconds))).Skip(skip).Take(MaxSongs)
        ];

        return new PlaylistDetails(Describe(playlist), skip, songs, skip + songs.Count < tracks.Count);
    }

    [McpServerTool(Name = "lanyard_playlists_add", Title = "Make a playlist", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Authorize(Roles = MusicRoles.ManagePlaylists)]
    [Description("Makes an empty playlist. Fill it with lanyard_playlists_add_songs.")]
    public async Task<PlaylistInfo> AddAsync(string name, string? description = null)
    {
        Playlist created = AgentCaller.Unwrap(await playlists.CreatePlaylistAsync(name, description));

        return Describe(await LoadAsync(created.Id));
    }

    [McpServerTool(Name = "lanyard_playlists_update", Title = "Rename a playlist", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Authorize(Roles = MusicRoles.ManagePlaylists)]
    [Description("Changes a playlist's name or description. Only what you pass is changed; an empty string clears the description.")]
    public async Task<PlaylistInfo> UpdateAsync(Guid playlistId, string? name = null, string? description = null)
    {
        PlaylistOverview playlist = await LoadAsync(playlistId);
        AgentCaller.Unwrap(await playlists.RenamePlaylistAsync(playlistId, name ?? playlist.Name, description ?? playlist.Description));

        return Describe(await LoadAsync(playlistId));
    }

    [McpServerTool(Name = "lanyard_playlists_remove", Title = "Delete a playlist", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Authorize(Roles = MusicRoles.ManagePlaylists)]
    [Description("Deletes a playlist. This can't be undone. Its songs stay in the library, and a kiosk playing it carries on. "
        + "Refused while the music schedule or an automation rule uses it.")]
    public async Task<PlaylistList> RemoveAsync(Guid playlistId, [Description("Delete it although a show uses it. That cue stops working.")] bool evenIfUsed = false)
    {
        await LoadAsync(playlistId);
        await showCues.RefuseIfUsedAsync(SceneCueKind.Music, playlistId, evenIfUsed);
        AgentCaller.Unwrap(await playlists.DeletePlaylistAsync(playlistId));

        return await ListAsync();
    }

    [McpServerTool(Name = "lanyard_playlists_add_songs", Title = "Add songs to a playlist", Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Authorize(Roles = MusicRoles.ManagePlaylists)]
    [Description("Adds up to 100 library songs to the end of a playlist, in the order given. Kiosks playing the playlist pick them up.")]
    public async Task<PlaylistAddResult> AddSongsAsync(Guid playlistId, Guid[] songIds)
    {
        await LoadAsync(playlistId);

        if (songIds.Length is 0 or > MaxAdded)
        {
            throw new McpException($"Give from 1 to {MaxAdded} songs.");
        }

        List<Guid> added = [];
        List<Guid> alreadyThere = [];
        List<SongProblem> notAdded = [];

        foreach (Guid songId in songIds.Distinct())
        {
            Result<bool> result = await playlists.AddSongToPlaylistAsync(songId, playlistId);

            if (!result.IsSuccess)
            {
                notAdded.Add(new SongProblem(songId, result.Error ?? "Couldn't add the song."));
            }
            else
            {
                (result.Data ? added : alreadyThere).Add(songId);
            }
        }

        return new PlaylistAddResult(Describe(await LoadAsync(playlistId)), added, alreadyThere, notAdded);
    }

    [McpServerTool(Name = "lanyard_playlists_change_song", Title = "Move or remove a playlist's song", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Authorize(Roles = MusicRoles.ManagePlaylists)]
    [Description("Moves a song to another place in a playlist, or takes it out. The song stays in the library.")]
    public async Task<PlaylistDetails> ChangeSongAsync(
        Guid playlistId,
        Guid songId,
        [Description("Its new place, 1 being first. Leave out to take the song out of the playlist.")] int? moveTo = null)
    {
        await LoadAsync(playlistId);

        AgentCaller.Unwrap(moveTo is int position
            ? await playlists.MoveSongAsync(playlistId, songId, position - 1)
            : await playlists.RemoveSongFromPlaylistAsync(playlistId, songId));

        return await GetAsync(playlistId);
    }

    private async Task<PlaylistOverview> LoadAsync(Guid playlistId) =>
        AgentCaller.Unwrap(await playlists.GetPlaylistOverviewsAsync()).FirstOrDefault(x => x.Id == playlistId)
        ?? throw new McpException("There's no such playlist. Call lanyard_playlists_list to see them.");

    private static PlaylistInfo Describe(PlaylistOverview x) => new(x.Id, x.Name, x.Description, x.SongCount, (int)Math.Round(x.TotalSeconds / 60));
}
