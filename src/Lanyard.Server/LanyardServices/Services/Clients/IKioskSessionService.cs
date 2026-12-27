using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Enum;

namespace Lanyard.Application.Services;

/// <summary>
/// Who is signed in on each kiosk screen right now. It is not a Lanyard login: the kiosk page stays
/// anonymous, with no cookie, role or company of its own. Held in memory only, so a page reload, a
/// kiosk restart or a server restart always leaves the screen signed out. KioskSignIns rows are a
/// record of what happened and are never read back to restore anything.
/// </summary>
public interface IKioskSessionService
{
    // Raised when somebody signs in or a sign-in ends. Handlers run on whichever thread caused it.
    event Action<KioskScreenKey>? OnChanged;

    // Raised after an Admin saves the kiosk's settings, for its open pages to read them again.
    event Action<Guid>? OnSettingsChanged;

    // How sign-in is set up on the screen, or null when the screen doesn't ask for it. With the show
    // the page is about to draw, also a screen with a Problem (so nothing is drawn) when that show
    // belongs on a screen staff sign in on and this isn't it.
    Task<Result<KioskSignInScreen?>> GetScreenAsync(Guid clientId, int displayIndex, Guid? showId = null, bool isTemporary = false);

    KioskPage OpenPage(Guid clientId, int displayIndex, string? viewerToken);

    // The page is going away: signs its person out.
    Task ClosePageAsync(KioskPage page);

    // The page calls this every few seconds. Missed for ConnectionGrace, the sign-in ends. It also
    // keeps the page's viewer token alive, so a kiosk nobody signed in on for days still takes one.
    void Seen(KioskPage page);

    // Who is signed in on this page, or null. Cheap enough to ask on every render.
    KioskSession? Current(KioskPage page);

    // Whether the page was opened by the kiosk itself. If not, nobody can sign in on it.
    bool IsFromKiosk(KioskPage page);

    // Somebody touched the screen, so the time without use starts again. Returns who is signed in,
    // or null if it had already run out: a late touch never brings a sign-in back.
    KioskSession? Touch(KioskPage page);

    // For anything somebody signed in is about to do or see: checks their account and the kiosk's
    // settings again, not just the time. Null means refuse.
    Task<KioskSession?> CheckAsync(KioskPage page);

    // Signs in somebody whose PIN or phone has already been checked (IKioskSignInService). Replaces
    // whoever was signed in on the screen, and signs the person out of any other kiosk.
    Task<Result<KioskSession>> StartAsync(KioskPage page, string userId, KioskSignInMethod method);

    Task SignOutAsync(KioskPage page);

    // For somebody's own phone, which signed them in with a QR code. They are never signed in on more
    // than one kiosk. The sign-in's id is what their phone last saw, so an old page can't end a newer one.
    KioskSession? OfPerson(string userId);
    Task SignOutPersonAsync(string userId, Guid signInId);

    // Starts the time without use again. The only way to on a screen with no touchscreen or mouse.
    KioskSession? KeepPersonSignedIn(string userId, Guid signInId);

    // Everybody signed in on the kiosk's screens, for an Admin to see and sign out.
    IReadOnlyList<KioskSession> OnKiosk(Guid clientId);
    Task SignOutByAdminAsync(Guid clientId, Guid signInId);

    // An Admin changed the kiosk's settings: ends what they no longer allow, straight away.
    Task SettingsChangedAsync(Guid clientId);

    // Ends sign-ins that have run out, lost their page or, with recheck, are no longer allowed.
    Task SweepAsync(bool recheck, CancellationToken cancellationToken = default);

    // Closes records nobody is signed in for: left open by an earlier run of the server, or by one
    // that was still running beside this one during a deploy.
    Task CloseLeftOpenAsync(CancellationToken cancellationToken = default);
}
