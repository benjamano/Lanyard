namespace Lanyard.Infrastructure.DTO;

/// <summary>A playlist as a list shows it: no members, just how many and how long.</summary>
public sealed record PlaylistOverview(Guid Id, string Name, string? Description, int SongCount, double TotalSeconds);

/// <summary>One song in a playlist, in playlist order.</summary>
public sealed record PlaylistTrack(Guid SongId, string Name, string AlbumName, double DurationSeconds, DateTime AddedUtc, int Position);

/// <summary>One song in the company's library.</summary>
public sealed record LibrarySong(Guid Id, string Name, string AlbumName, double DurationSeconds, DateTime CreateDate);

/// <summary>
/// A library search. <see cref="PlaylistId"/> keeps it to one playlist's songs. <see cref="CompanyId"/>
/// scopes it to a company explicitly - needed on a kiosk screen, which runs signed out as the
/// system tenant and so has no company filter of its own.
/// </summary>
public sealed record MusicSongQuery(string? Search, int Skip, int Take, Guid? PlaylistId = null, int? CompanyId = null);

/// <summary>One page of a longer list, with how many there are in all.</summary>
public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Total);

/// <summary>A kiosk as the Music page lists it.</summary>
public sealed record MusicKiosk(Guid Id, string Name, bool IsConnected, int? LocationId = null);
