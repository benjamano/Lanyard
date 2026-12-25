// statusBarColor.js
// Android colours the installed app's status bar (and Chrome's toolbar) from
// <meta name="theme-color">, and re-reads it whenever it changes. The company's accent
// colour is only known once MainLayout/Login resolve branding over the circuit, so it's
// cached here and re-applied synchronously on the next load - otherwise every cold start
// would flash the default colour before switching. Signed in, the server puts the company's colour on
// <html> (data-accent), which is right even in a new browser or after the company changes it; only
// a demo visitor's own colour, which the server doesn't know, comes before it. Must load after the
// meta tag in <head>.
//
// The same colour is Lanyard UI's accent (--ly-accent, see css/lanyard-ui.css), so it's written
// onto <html> here too, along with a text colour that stays readable on top of it.
(() => {
    const storageKey = 'lanyard:status-bar-color';
    const isHexColor = value => typeof value === 'string' && /^#[0-9a-f]{6}$/i.test(value);

    // WCAG relative luminance and contrast.
    const rgb = hex => [1, 3, 5].map(i => parseInt(hex.slice(i, i + 2), 16));
    const luminance = channels => {
        const [r, g, b] = channels.map(v => {
            const c = v / 255;
            return c <= 0.03928 ? c / 12.92 : Math.pow((c + 0.055) / 1.055, 2.4);
        });
        return 0.2126 * r + 0.7152 * g + 0.0722 * b;
    };
    const contrast = (a, b) => {
        const [hi, lo] = [luminance(a), luminance(b)].sort((x, y) => y - x);
        return (hi + 0.05) / (lo + 0.05);
    };

    // White or near-black text on the accent, whichever contrasts more.
    const onColor = hex =>
        contrast(rgb(hex), [255, 255, 255]) >= contrast(rgb(hex), [22, 22, 26]) ? '#ffffff' : '#16161a';

    // The accent as text (links, the current tab): moved towards black or white only as far as it
    // needs to be readable on that theme's background, so a yellow brand doesn't get yellow links.
    const readableOn = (hex, background, towards) => {
        const from = rgb(hex);
        for (let step = 0; step <= 20; step++) {
            const mixed = from.map(v => Math.round(v + (towards - v) * step / 20));
            if (contrast(mixed, background) >= 5) {
                return `rgb(${mixed.join(' ')})`;
            }
        }
        return towards ? '#ffffff' : '#000000';
    };

    const apply = color => {
        const meta = document.querySelector('meta[name="theme-color"]');
        if (meta) {
            meta.setAttribute('content', color);
        }

        const root = document.documentElement;
        root.style.setProperty('--ly-accent', color);
        root.style.setProperty('--ly-on-accent', onColor(color));
        root.style.setProperty('--ly-accent-on-light', readableOn(color, [246, 246, 247], 0));
        root.style.setProperty('--ly-accent-on-dark', readableOn(color, [26, 26, 31], 255));
    };

    let cached = null;
    let isTryingOwnColour = false;
    try {
        cached = localStorage.getItem(storageKey);
        isTryingOwnColour = localStorage.getItem('lanyard:demo-branding') !== null;
    } catch { }

    const signedIn = document.documentElement.dataset.accent;
    const first = [isTryingOwnColour ? cached : signedIn, cached, signedIn].find(isHexColor);
    if (first) {
        apply(first);
    }

    window.lanyardSetStatusBarColor = color => {
        if (!isHexColor(color)) {
            return;
        }

        apply(color);

        try { localStorage.setItem(storageKey, color); } catch { }
    };
})();
