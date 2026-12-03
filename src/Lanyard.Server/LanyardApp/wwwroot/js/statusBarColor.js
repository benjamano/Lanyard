// statusBarColor.js
// Android colours the installed app's status bar (and Chrome's toolbar) from
// <meta name="theme-color">, and re-reads it whenever it changes. The company's accent
// colour is only known once MainLayout/Login resolve branding over the circuit, so it's
// cached here and re-applied synchronously on the next load - otherwise every cold start
// would flash the default colour before switching. Must load after the meta tag in <head>.
//
// The same colour is Lanyard UI's accent (--ly-accent, see css/lanyard-ui.css), so it's written
// onto <html> here too, along with a text colour that stays readable on top of it.
(() => {
    const storageKey = 'lanyard:status-bar-color';
    const isHexColor = value => typeof value === 'string' && /^#[0-9a-f]{6}$/i.test(value);

    // White or near-black text on the accent, whichever contrasts more (WCAG relative luminance).
    const onColor = hex => {
        const channel = i => {
            const c = parseInt(hex.substr(i, 2), 16) / 255;
            return c <= 0.03928 ? c / 12.92 : Math.pow((c + 0.055) / 1.055, 2.4);
        };
        const l = 0.2126 * channel(1) + 0.7152 * channel(3) + 0.0722 * channel(5);
        return (1.05 / (l + 0.05)) >= ((l + 0.05) / 0.05) ? '#ffffff' : '#16161a';
    };

    const apply = color => {
        const meta = document.querySelector('meta[name="theme-color"]');
        if (meta) {
            meta.setAttribute('content', color);
        }

        const root = document.documentElement;
        root.style.setProperty('--ly-accent', color);
        root.style.setProperty('--ly-on-accent', onColor(color));
    };

    try {
        const cached = localStorage.getItem(storageKey);
        if (isHexColor(cached)) {
            apply(cached);
        }
    } catch { }

    window.lanyardSetStatusBarColor = color => {
        if (!isHexColor(color)) {
            return;
        }

        apply(color);

        try { localStorage.setItem(storageKey, color); } catch { }
    };
})();
