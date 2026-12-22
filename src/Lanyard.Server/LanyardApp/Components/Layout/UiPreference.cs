namespace Lanyard.App.Components.Layout;

// Which look this browser has chosen: the classic Fluent one (the default) or the new one, while
// that's in preview. Kept in a cookie so the server can render the right one from the first byte -
// App.razor reads it and Routes.razor cascades it to everything that differs between the two.
// Changed by window.lanyardSetLook (app.js), which reloads the page.
public sealed record UiPreference(bool IsNew)
{
    public const string CookieName = "lanyard.look";
    public const string NewValue = "new";
}
