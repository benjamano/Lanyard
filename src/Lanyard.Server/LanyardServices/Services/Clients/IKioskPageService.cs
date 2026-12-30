using Lanyard.Infrastructure.DTO.Clients;

namespace Lanyard.Application.Services;

/// <summary>
/// The kiosk pages open right now that were opened by the kiosk itself, which a page shows by its
/// viewer token. Keeps those tokens working for as long as the page is open, and has a kiosk open a
/// screen's page again when the one there has no token that works.
/// </summary>
public interface IKioskPageService
{
    /// <summary>
    /// A page is on screen. Null when its token doesn't work: that page is never counted, never given a
    /// token, and never the reason a screen is opened again. <paramref name="showToken"/> puts a newer
    /// token in the page's address and says whether it did. <paramref name="loadAgain"/> loads the page from
    /// that address, and says whether it could.
    /// </summary>
    KioskOpenPage? Open(Guid clientId, int displayIndex, string? viewerToken, Func<string, Task<bool>> showToken, Func<Task<bool>> loadAgain);

    void Close(KioskOpenPage page);

    /// <summary>Somebody touched a page for this screen. Any page may say so: all it can do is put off opening the screen again.</summary>
    void Used(Guid clientId, int displayIndex);

    /// <summary>Uses every open page's token, gives newer ones, and opens screens again that need it.</summary>
    Task CheckAsync(CancellationToken cancellationToken = default);
}

public sealed class KioskOpenPage(KioskScreenKey screen, string token, Guid? credentialId, int? companyId, DateTime givenUtc, Func<string, Task<bool>> showToken, Func<Task<bool>> loadAgain)
{
    public KioskScreenKey Screen => screen;

    /// <summary>The token the page opened with, which everything on it goes on using.</summary>
    internal string Token => token;

    /// <summary>The enrolment the token came from. None for a kiosk with no credential of its own.</summary>
    internal Guid? CredentialId => credentialId;
    internal int? CompanyId => companyId;

    /// <summary>When the token was given out.</summary>
    internal DateTime GivenUtc => givenUtc;

    /// <summary>When a newer one can next be tried, after the page didn't take the last.</summary>
    internal DateTime NextTokenUtc { get; set; }

    /// <summary>The token in the page's address, for when it next loads.</summary>
    internal string AddressToken { get; set; } = token;

    /// <summary>Its token was used at the last check, as everything about it was in order.</summary>
    internal bool Kept { get; set; }

    /// <summary>Since when it's been due to load again, and when it can next be tried.</summary>
    internal DateTime? DueUtc { get; set; }
    internal DateTime NextLoadUtc { get; set; }

    internal Func<string, Task<bool>> ShowToken => showToken;
    internal Func<Task<bool>> LoadAgain => loadAgain;
}

/// <summary>How long everything about kiosk pages waits. Tests shorten them.</summary>
public sealed record KioskPageTimes
{
    /// <summary>How old the token in a page's address gets before it's given a newer one.</summary>
    public TimeSpan NewTokenAfter { get; init; } = TimeSpan.FromDays(1);

    /// <summary>
    /// How old the token a page opened with gets before the page is loaded again, to go on with the one in its
    /// address. Rare, as a new release loads every page again too. It leaves over a week to find a quiet
    /// moment before the first stops working.
    /// </summary>
    public TimeSpan LoadAgainAfter { get; init; } = TimeSpan.FromDays(21);

    /// <summary>After a page didn't take the newer token it was given.</summary>
    public TimeSpan NextTokenTryAfter { get; init; } = TimeSpan.FromHours(1);

    /// <summary>After the server starts, so pages have time to reconnect before any is thought missing.</summary>
    public TimeSpan ServerStart { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How long a screen must have had no working page, and the kiosk the same connection.</summary>
    public TimeSpan MissingFor { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>After somebody last touched the screen.</summary>
    public TimeSpan NotUsedFor { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>The longest that touching the screen puts it off, so nothing can put it off for good.</summary>
    public TimeSpan UsePutsOffFor { get; init; } = TimeSpan.FromHours(12);

    /// <summary>The longest to wait for a scene with a video in it to end.</summary>
    public TimeSpan VideoPutsOffFor { get; init; } = TimeSpan.FromMinutes(30);

    public TimeSpan SecondTryAfter { get; init; } = TimeSpan.FromHours(1);
    public TimeSpan LaterTriesAfter { get; init; } = TimeSpan.FromDays(1);

    public TimeSpan CheckEvery { get; init; } = TimeSpan.FromMinutes(1);
}
