using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.VideoStreaming;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;

namespace Lanyard.Application.Services;

/// <summary>Where something on a dashboard was pressed: which widget, and the kiosk screen it's on, if it's on one.</summary>
/// <param name="ViewerToken">The token the kiosk's window was opened with.</param>
/// <param name="Page">On a screen staff sign in on, its page. Used instead of the kiosk and token.</param>
/// <param name="IsTap">By hand, where a quick second press is an accident.</param>
public sealed record WidgetPress(Guid WidgetId, Guid? KioskId = null, string? ViewerToken = null, KioskPage? Page = null, bool IsTap = true)
{
    internal Guid? ScreenKioskId => Page?.Screen.ClientId ?? KioskId;
    internal string? ScreenToken => Page is null ? ViewerToken : Page.ViewerToken;
}

/// <summary>A widget as it was last saved, and its dashboard's company.</summary>
public sealed record PressedWidget(DashboardWidget Widget, int CompanyId);

/// <summary>
/// Whether whoever pressed a widget that runs lighting scenes or automation rules may. Goes by the saved
/// widget, never by what the press says about it.
/// </summary>
public sealed class DashboardPressCheck(ISecurityService security, IVideoStreamTokenService viewerTokens, IKioskSessionService kioskSessions)
{
    public const string SignInAgain = "Sign in again to do that.";
    public const string SignInFirst = "Sign in on this screen to do that.";
    public const string WidgetGone = "This widget has been removed from the dashboard.";

    private static readonly string[] Roles = ["Admin", "Manager", "CanManageDmxSystems"];

    /// <param name="notAllowed">What to say to somebody signed in without a role for it.</param>
    /// <param name="isFor">Whether the widget is still one that does what was asked.</param>
    /// <param name="actsOn">The kiosk it acts on, if it acts on one, which has to be the company's too.</param>
    public async Task<Result<PressedWidget>> CheckAsync(
        ApplicationDbContext ctx, WidgetPress press, string notAllowed, Func<DashboardWidget, bool> isFor, Func<DashboardWidget, Guid?>? actsOn = null)
    {
        // By its dashboard, so somebody signed in only ever reaches their own company's.
        var found = await ctx.Dashboards
            .AsNoTracking()
            .TagWith("The saved dashboard widget that was pressed, with its dashboard's company")
            .TagWithCallSite()
            .Where(d => d.IsActive)
            .SelectMany(d => d.Widgets.Where(w => w.Id == press.WidgetId && w.IsActive), (d, w) => new { d.CompanyId, Widget = w })
            .FirstOrDefaultAsync();

        if (found is null || !isFor(found.Widget))
        {
            return Result<PressedWidget>.Fail(WidgetGone);
        }

        if (await WhyNotAsync(found.Widget, press, notAllowed) is string why)
        {
            return Result<PressedWidget>.Fail(why);
        }

        List<Guid> kiosks = [.. new[] { actsOn?.Invoke(found.Widget), press.ScreenKioskId }.OfType<Guid>().Distinct()];

        if (kiosks.Count > 0)
        {
            int ours = await ctx.Clients
                .AsNoTracking()
                .TagWith("Whether the kiosk a pressed widget acts on, and the one it's shown on, are in the dashboard's company")
                .TagWithCallSite()
                .CountAsync(c => kiosks.Contains(c.Id) && c.CompanyId == found.CompanyId);

            if (ours != kiosks.Count)
            {
                return Result<PressedWidget>.Fail("Kiosk not found.");
            }
        }

        return Result<PressedWidget>.Ok(new PressedWidget(found.Widget, found.CompanyId));
    }

    /// <summary>
    /// Null when they may: staff signed in on the kiosk, somebody signed in to Lanyard with a role for it, or
    /// a kiosk's own screen with nobody signed in, if the widget is set to work there.
    /// </summary>
    public async Task<string?> WhyNotAsync(DashboardWidget widget, WidgetPress press, string notAllowed)
    {
        if (press.Page is KioskPage page && await kioskSessions.CheckAsync(page) is not null)
        {
            return null;
        }

        if (await security.IsUserLoggedIn())
        {
            foreach (string role in Roles)
            {
                if (await security.IsCurrentUserInRoleAsync(role))
                {
                    return null;
                }
            }

            return notAllowed;
        }

        if (press.ScreenKioskId is not Guid kiosk)
        {
            return SignInAgain;
        }

        if (!widget.IsUsableOnKiosk(signedIn: false))
        {
            return SignInFirst;
        }

        return viewerTokens.ValidateViewerToken(kiosk, press.ScreenToken) ? null : KioskTextWidgetService.NotAKioskMessage;
    }

    /// <summary>The name of whoever is signed in, for a log staff read. Null when nobody is.</summary>
    public async Task<string?> WhoAsync(WidgetPress press)
    {
        if (press.Page is KioskPage page && await kioskSessions.CheckAsync(page) is { } session)
        {
            return session.DisplayName;
        }

        return (await security.GetCurrentUserProfileAsync()).Data is UserProfile user
            ? $"{user.FirstName} {user.LastName}".Trim() is { Length: > 0 } name ? name : user.UserName
            : null;
    }
}
