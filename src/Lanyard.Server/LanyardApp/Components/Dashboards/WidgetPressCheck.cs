using Lanyard.Application.Services;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.VideoStreaming;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Lanyard.App.Components.Dashboards;

/// <summary>
/// Whether what a widget does when it's pressed may go ahead: for somebody signed in, by their role; on a
/// kiosk's own screen, where nobody is, by the token its window was opened with. Ask when it's pressed as
/// well as when it's drawn. Kiosks staff sign in on have <see cref="Kiosk.SignIn.KioskWidgetAccess"/> on top of this.
/// </summary>
public sealed class WidgetPressCheck(ISecurityService security, IVideoStreamTokenService viewerTokens, INotificationService toasts)
{
    public const string SignInAgain = "Sign in again to do that.";

    /// <summary>For what to draw.</summary>
    /// <param name="kiosk">The kiosk the widget is shown on, or null away from one.</param>
    /// <param name="roles">Who may, if signed in. None means anybody who is.</param>
    public async Task<bool> AllowsAsync(KioskScreen? kiosk, params string[] roles)
    {
        if (!await security.IsUserLoggedIn())
        {
            return IsKiosk(kiosk);
        }

        foreach (string role in roles)
        {
            if (await security.IsCurrentUserInRoleAsync(role))
            {
                return true;
            }
        }

        return roles.Length == 0;
    }

    /// <summary>The same, for something that was pressed. Says why when it may not.</summary>
    /// <param name="wrongRole">What to say to somebody signed in without the role.</param>
    public async Task<bool> AllowsPressAsync(KioskScreen? kiosk, string wrongRole = SignInAgain, params string[] roles)
    {
        if (await AllowsAsync(kiosk, roles))
        {
            return true;
        }

        string why = await security.IsUserLoggedIn() ? wrongRole : WhyNot(kiosk);

        if (kiosk?.Say is Action<string> say)
        {
            say(why);
        }
        else
        {
            toasts.ShowError(why);
        }

        return false;
    }

    /// <summary>Whether this is a kiosk's own screen, by its token.</summary>
    public bool IsKiosk(KioskScreen? kiosk) => kiosk is not null && viewerTokens.ValidateViewerToken(kiosk.ClientId, kiosk.ViewerToken);

    /// <summary>Why nothing can be pressed where nobody is signed in.</summary>
    public static string WhyNot(KioskScreen? kiosk) => kiosk is null ? SignInAgain : KioskTextWidgetService.NotAKioskMessage;
}
