namespace Lanyard.App.Components.Layout;

// Which look this browser uses: the new one (Lanyard UI, the default since 1.5.0) or the classic Fluent
// one, which a browser can still choose for now. Kept in a cookie so the server can render the right
// one from the first byte - App.razor reads it and Routes.razor cascades it to everything that differs
// between the two. Changed by window.lanyardSetLook (app.js), which reloads the page.
public sealed record UiPreference(bool IsNew)
{
    public const string CookieName = "lanyard.look";
    public const string NewValue = "new";
    public const string ClassicValue = "classic";

    // The new look unless this browser chose the classic one. The pages a kiosk opens by itself (shows
    // on /kiosk and the video publisher) are the exception: they were built without the new look's
    // stylesheet and have nobody in front of them to choose, so they only get it when asked for.
    public static bool UsesNewLook(string? cookieValue, string? path)
    {
        if (cookieValue == NewValue)
        {
            return true;
        }

        return cookieValue != ClassicValue && !IsKioskOutput(path);
    }

    private static bool IsKioskOutput(string? path)
    {
        string trimmed = (path ?? string.Empty).TrimEnd('/');

        return IsUnder(trimmed, "/kiosk") || IsUnder(trimmed, "/video-publisher");
    }

    private static bool IsUnder(string path, string root) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);
}
