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

    // How sign-in is set up on the screen, or null when the screen doesn't ask for it.
    Task<Result<KioskSignInScreen?>> GetScreenAsync(Guid clientId, int displayIndex);

    KioskPage OpenPage(Guid clientId, int displayIndex, string? viewerToken);

    // The page is going away: signs its person out.
    Task ClosePageAsync(KioskPage page);

    // The page calls this every few seconds. Missed for ConnectionGrace, the sign-in ends. It also
    // keeps the page's viewer token alive, so a kiosk nobody signed in on for days still takes one.
    void Seen(KioskPage page);

    // Who is signed in on this page, or null. Cheap enough to ask on every render.
    KioskSession? Current(KioskPage page);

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

    // Ends sign-ins that have run out, lost their page or, with recheck, are no longer allowed.
    Task SweepAsync(bool recheck, CancellationToken cancellationToken = default);

    // Closes records nobody is signed in for: left open by an earlier run of the server, or by one
    // that was still running beside this one during a deploy.
    Task CloseLeftOpenAsync(CancellationToken cancellationToken = default);
}
