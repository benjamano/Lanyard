using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Lanyard.App.Components.Layout.Staff;

/// <summary>
/// Changes the accent colour without losing the person's light/dark choice. The colour-only
/// IThemeService.SetThemeAsync(string) re-derives the mode from Fluent's own state, which isn't
/// loaded from storage yet on a fresh page, so it saved the theme back without the mode and the
/// sign-in pages always came up light.
/// </summary>
public static class ThemeAccent
{
    public static async Task ApplyAsync(IThemeService themeService, IJSRuntime js, string colour)
    {
        string? storedMode = await js.InvokeAsync<string?>("lanyardGetStoredThemeMode");

        ThemeMode mode = storedMode switch
        {
            "dark" => ThemeMode.Dark,
            "light" => ThemeMode.Light,
            _ => ThemeMode.System
        };

        await themeService.SetThemeAsync(new ThemeSettings(colour, 0, 0, mode, true));
    }
}
