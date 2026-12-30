using Microsoft.AspNetCore.Http;

namespace Lanyard.Application.Services.MobileApp;

/// <summary>
/// How the iPhone and Android store apps (src/Lanyard.Mobile) are treated differently from a browser:
/// they open straight on the sign-in page rather than the public homepage, and the first sign-in on a
/// phone goes through the /welcome screens (notifications, Face ID or fingerprint) before the app proper.
/// </summary>
public static class LanyardAppWelcome
{
    public const string WelcomePath = "/welcome";

    // Set when the welcome screens are first shown on this phone, so they only ever show once per phone.
    // Lives on the device rather than the account because notifications are set up per device too.
    public const string CookieName = "lanyard_app_welcomed";

    private const string GetStartedPath = "/get-started";

    /// <summary>
    /// True for the store app's web view, which adds "LanyardApp" to its user agent (capacitor.config.ts).
    /// Only ever decides what to show, never what anyone may do.
    /// </summary>
    public static bool IsLanyardApp(string? userAgent)
    {
        return userAgent?.Contains("LanyardApp", StringComparison.Ordinal) ?? false;
    }

    /// <summary>
    /// A signed-out app visitor asking for the public homepage goes to the sign-in page instead:
    /// the homepage sells Lanyard to venues, which means nothing to someone who has installed the app.
    /// </summary>
    public static bool ShouldSkipPublicHome(string path, bool isAuthenticated, string? userAgent)
    {
        return !isAuthenticated
            && (path.Length == 0 || path == "/")
            && IsLanyardApp(userAgent);
    }

    /// <summary>
    /// Where to send someone straight after they sign in. <paramref name="localReturnUrl"/> must already
    /// be checked as local (or null). The app's first sign-in on this phone goes to the welcome screens,
    /// which carry on to the return URL afterwards.
    /// </summary>
    public static string AfterSignIn(string? userAgent, bool alreadyWelcomed, string? localReturnUrl)
    {
        // Url.IsLocalUrl also accepts app-relative "~/rota"; the welcome screens only take "/rota".
        string destination = string.IsNullOrEmpty(localReturnUrl) ? "/"
            : localReturnUrl.StartsWith("~/", StringComparison.Ordinal) ? localReturnUrl[1..]
            : localReturnUrl;

        if (alreadyWelcomed || !IsLanyardApp(userAgent))
        {
            return destination;
        }

        // Get Started is the same set-up as the welcome screens, so it isn't worth showing straight after.
        bool headedToGetStarted = destination.StartsWith(GetStartedPath, StringComparison.OrdinalIgnoreCase);

        return destination == "/" || headedToGetStarted
            ? WelcomePath
            : $"{WelcomePath}?returnUrl={Uri.EscapeDataString(destination)}";
    }

    /// <summary>Where the welcome screens finish: the return URL if it's a path on this site, else Home.</summary>
    public static string SafeReturnUrl(string? returnUrl)
    {
        return !string.IsNullOrEmpty(returnUrl)
            && returnUrl.StartsWith('/')
            && !returnUrl.StartsWith("//", StringComparison.Ordinal)
            && !returnUrl.StartsWith("/\\", StringComparison.Ordinal)
            && !returnUrl.StartsWith(WelcomePath, StringComparison.OrdinalIgnoreCase)
            ? returnUrl
            : "/";
    }

    public static bool HasBeenWelcomed(HttpRequest request)
    {
        return request.Cookies.ContainsKey(CookieName);
    }

    public static void MarkWelcomed(HttpResponse response)
    {
        response.Cookies.Append(CookieName, "1", new CookieOptions
        {
            Expires = DateTimeOffset.UtcNow.AddYears(5),
            IsEssential = true,
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = response.HttpContext.Request.IsHttps,
            Path = "/"
        });
    }
}
