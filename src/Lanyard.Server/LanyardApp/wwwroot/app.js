// Writes the ASP.NET culture cookie from the interactive account page (a Blazor circuit has no
// HTTP response to set cookies on). The page then reloads so the new circuit picks it up.
window.appCulture = {
    set(cookie) {
        document.cookie = cookie;
    }
};

// Switches between the classic look and the new one for this browser (see UiPreference.cs). The two use
// different layouts and stylesheets, so the page reloads.
window.lanyardSetLook = look => {
    const secure = location.protocol === 'https:' ? '; secure' : '';
    // The new look is the default, so choosing it just clears the choice.
    document.cookie = look === 'classic'
        ? `lanyard.look=classic; path=/; max-age=31536000; samesite=lax${secure}`
        : `lanyard.look=; path=/; max-age=0; samesite=lax${secure}`;

    // The number on the app's icon is kept up to date by the new look alone (lanyardShell.js), so
    // it leaves with it; otherwise it would sit there, never changing.
    if (look !== 'new') {
        try {
            const badge = window.Capacitor?.Plugins?.Badge;
            (badge ? badge.clear() : navigator.clearAppBadge?.())?.catch?.(() => { });
        } catch {
            // Nothing to clear.
        }
    }

    location.reload();
};
