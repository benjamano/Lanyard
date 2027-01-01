using Lanyard.Application.Services;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Models;

namespace Lanyard.App.Components.Kiosk.SignIn;

/// <summary>
/// Who is signed in on the kiosk screen this is drawn on. KioskSignInShell cascades a new one each time
/// that changes. Null everywhere else, a kiosk screen without sign-in included, and nothing is held back there.
/// </summary>
public sealed class KioskAccess(KioskSignInScreen screen, KioskPage? page, KioskSession? session, IKioskSessionService sessions, Action openSignIn, Action? onCheckFailed = null, IKioskSignInLogService? log = null)
{
    public KioskSignInScreen Screen => screen;

    public KioskSession? Session => session;

    public KioskPage? Page => page;

    public bool SignedIn => session is not null;

    internal Task RecordAsync(string what, bool merge) => log?.RecordAsync(screen.Key, screen.CompanyId, session?.SignInId, what, merge) ?? Task.CompletedTask;

    public void OpenSignIn() => openSignIn();

    /// <summary>Who is signed in, with their account and the kiosk's settings checked again. Null means nobody.</summary>
    public async Task<KioskSession?> CheckAsync()
    {
        KioskSession? now = page is null || session is null ? null : await sessions.CheckAsync(page);

        // Somebody else may have signed in since this was drawn.
        return now?.SignInId == session?.SignInId ? now : null;
    }

    /// <summary>The same, for something that was pressed. Says so on the screen when they are still signed in but it couldn't be checked.</summary>
    internal async Task<bool> CheckPressAsync()
    {
        if (await CheckAsync() is not null)
        {
            return true;
        }

        if (page is not null && session is not null && sessions.Current(page)?.SignInId == session.SignInId)
        {
            onCheckFailed?.Invoke();
        }

        return false;
    }
}

/// <summary>The same for one widget. DashboardGrid cascades it, so whatever the widget is made of can ask before it acts.</summary>
public sealed class KioskWidgetAccess(KioskAccess kiosk, DashboardWidget widget)
{
    public KioskAccess Kiosk => kiosk;

    /// <summary>For what to draw. Not enough to act on: see <see cref="KioskAccessExtensions.AllowsAsync"/>.</summary>
    public bool CanUse => widget.IsUsableOnKiosk(kiosk.SignedIn);

    internal async Task<bool> CheckAsync() => kiosk.SignedIn ? await kiosk.CheckPressAsync() : CanUse;
}

public static class KioskAccessExtensions
{
    /// <summary>
    /// Ask at the start of anything a widget does when it is pressed. False when nobody is signed in on the
    /// kiosk any more, or the widget is only to look at. Always true away from a screen staff sign in on.
    /// </summary>
    public static async Task<bool> AllowsAsync(this KioskWidgetAccess? access) => access is null || await access.CheckAsync();

    /// <summary>
    /// Say what was done, once it has worked, as it reads after a name: "Paused the music". Use merge for
    /// what happens many times over, such as a volume being dragged. Does nothing away from a screen staff sign in on.
    /// </summary>
    public static Task DidAsync(this KioskWidgetAccess? access, string what, bool merge = false) => access?.Kiosk.RecordAsync(what, merge) ?? Task.CompletedTask;

    /// <summary>Whether what is only for staff may be read now. See the names switch on What's on today.</summary>
    public static async Task<bool> StaffMaySeeAsync(this KioskWidgetAccess? access) => access is null || await access.Kiosk.CheckAsync() is not null;
}
