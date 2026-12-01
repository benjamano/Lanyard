// lanyardMobile.js - the parts of the iPhone and Android apps (src/Lanyard.Mobile) that live on the
// site. The apps show the live site in a web view, so almost everything just works; this file adds
// the one thing that has to work without a server: seeing your own shifts with no signal.
//
// - Online and signed in: fetches /api/mobile/my-shifts on every page load and whenever the app comes
//   back to the front, and saves it on the phone (Capacitor Preferences).
// - Offline: shows the saved copy over the page, with when it was last updated and a Try again button.
// - Signed out (the fetch gets the login redirect, or 401/404): the saved copy is wiped, so a shared
//   phone never shows the last person's shifts. Signing out also wipes it (PushSignOut.cs).
//
// Read-only on purpose: nothing is ever queued to send later.
//
// Does nothing at all in a normal browser. The same file is bundled into the apps for their offline
// start page (offline.html), which calls lanyardMobile.renderSaved() directly.
window.lanyardMobile = (() => {
    const STORAGE_KEY = 'lanyard.savedShifts';
    const OVERLAY_ID = 'lanyard-saved-shifts';
    const ENDPOINT = '/api/mobile/my-shifts';

    const capacitor = () => window.Capacitor;
    const isNative = () => {
        try {
            return !!capacitor()?.isNativePlatform?.();
        } catch {
            return false;
        }
    };
    const preferences = () => capacitor()?.Plugins?.Preferences;

    // ---- storage: Capacitor Preferences in the app, localStorage otherwise (tests, offline.html in
    // a desktop browser). Every call copes with failure; a missing copy just means nothing to show.

    async function save(snapshot) {
        const value = JSON.stringify(snapshot);
        try {
            const prefs = preferences();
            if (prefs) {
                await prefs.set({ key: STORAGE_KEY, value });
            } else {
                localStorage.setItem(STORAGE_KEY, value);
            }
        } catch {
            // Not saved this time; the previous copy (if any) stays.
        }
    }

    async function load() {
        try {
            const prefs = preferences();
            const value = prefs ? (await prefs.get({ key: STORAGE_KEY }))?.value : localStorage.getItem(STORAGE_KEY);
            if (!value) {
                return null;
            }
            const snapshot = JSON.parse(value);
            return snapshot && Array.isArray(snapshot.shifts) ? snapshot : null;
        } catch {
            return null;
        }
    }

    async function clear() {
        try {
            await preferences()?.remove({ key: STORAGE_KEY });
        } catch {
            // Fall through to localStorage.
        }
        try {
            localStorage.removeItem(STORAGE_KEY);
        } catch {
            // Nothing stored.
        }
    }

    // ---- refreshing

    let refreshing = null;

    async function refresh() {
        if (!isNative() || navigator.onLine === false) {
            return;
        }
        if (refreshing) {
            return refreshing;
        }

        refreshing = (async () => {
            try {
                // manual: a signed-out session's login redirect comes back as an opaque response
                // instead of the login page's HTML.
                const response = await fetch(ENDPOINT, {
                    credentials: 'same-origin',
                    redirect: 'manual',
                    cache: 'no-store',
                    headers: { Accept: 'application/json' }
                });

                if (response.type === 'opaqueredirect' || response.status === 401 || response.status === 403 || response.status === 404) {
                    await clear();
                    return;
                }

                if (!response.ok) {
                    return; // A server hiccup: keep the copy we have.
                }

                await save(await response.json());
            } catch {
                // Offline or the server unreachable: keep the copy we have.
            } finally {
                refreshing = null;
            }
        })();

        return refreshing;
    }

    // ---- rendering (shared with the app's offline.html)

    const escape = text => String(text ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

    function todayKey() {
        // The phone's own date: good enough to mark "Today" and drop days already gone.
        const now = new Date();
        const pad = n => String(n).padStart(2, '0');
        return `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())}`;
    }

    const STYLE = `
        .lsm { position: fixed; inset: 0; z-index: 100000; overflow-y: auto; -webkit-overflow-scrolling: touch;
               background: #f5f5f5; color: #242424; font-family: "Segoe UI", system-ui, -apple-system, Roboto, sans-serif;
               padding: max(16px, env(safe-area-inset-top)) 16px max(24px, env(safe-area-inset-bottom)); box-sizing: border-box; }
        .lsm * { box-sizing: border-box; }
        .lsm-inner { max-width: 560px; margin: 0 auto; }
        .lsm h1 { font-size: 24px; font-weight: 600; margin: 8px 0 4px; }
        .lsm-banner { display: flex; gap: 12px; align-items: center; justify-content: space-between; flex-wrap: wrap;
                      background: #fff4ce; color: #4a3b00; border-radius: 8px; padding: 12px; margin: 12px 0 16px; font-size: 14px; }
        .lsm-retry { appearance: none; border: 0; border-radius: 6px; background: #167a47; color: #fff; font: inherit;
                     font-weight: 600; padding: 8px 16px; min-height: 40px; cursor: pointer; }
        .lsm-day { font-size: 13px; font-weight: 600; text-transform: uppercase; letter-spacing: .03em; color: #616161; margin: 16px 0 6px; }
        .lsm-shift { background: #fff; border-radius: 8px; padding: 12px 14px; margin-bottom: 8px; border-left: 4px solid #167a47;
                     box-shadow: 0 1px 2px rgba(0,0,0,.08); }
        .lsm-time { font-size: 17px; font-weight: 600; display: flex; gap: 8px; align-items: center; }
        .lsm-today { font-size: 12px; font-weight: 600; background: #167a47; color: #fff; border-radius: 10px; padding: 1px 8px; }
        .lsm-meta { font-size: 14px; color: #616161; margin-top: 4px; }
        .lsm-empty { background: #fff; border-radius: 8px; padding: 16px; color: #616161; }
        @media (prefers-color-scheme: dark) {
            .lsm { background: #1f1f1f; color: #f0f0f0; }
            .lsm-banner { background: #463100; color: #f9e2a2; }
            .lsm-day, .lsm-meta, .lsm-empty { color: #adadad; }
            .lsm-shift, .lsm-empty { background: #292929; box-shadow: none; }
        }`;

    // The saved-shifts screen as HTML. `snapshot` is what /api/mobile/my-shifts returned (or null).
    function html(snapshot) {
        const today = todayKey();
        const shifts = (snapshot?.shifts ?? []).filter(s => !s.date || s.date >= today);

        let body;
        if (!snapshot) {
            body = `<div class="lsm-empty">No shifts are saved on this phone yet. Open Lanyard once while you have signal and your shifts for the next ${6} weeks will be kept here.</div>`;
        } else if (shifts.length === 0) {
            body = `<div class="lsm-empty">You have no published shifts in the next ${escape(snapshot.weeksAhead ?? 6)} weeks.</div>`;
        } else {
            let lastDay = null;
            body = shifts.map(s => {
                const heading = s.date !== lastDay ? `<div class="lsm-day">${escape(s.dayLabel)}</div>` : '';
                lastDay = s.date;
                const meta = [s.position && s.location ? `${s.position} at ${s.location}` : (s.position || s.location),
                    s.breakMinutes > 0 ? `${s.breakMinutes} min break` : null,
                    s.paidHours].filter(Boolean).map(escape).join(' · ');
                const todayBadge = s.date === today ? '<span class="lsm-today">Today</span>' : '';
                return `${heading}<div class="lsm-shift"><div class="lsm-time">${escape(s.timeRange)} ${todayBadge}</div><div class="lsm-meta">${meta}</div></div>`;
            }).join('');
        }

        const updated = snapshot?.fetchedLabel ? `Last updated ${escape(snapshot.fetchedLabel)}.` : '';

        return `<style>${STYLE}</style>
            <div class="lsm-inner" role="main">
                <h1>My Shifts</h1>
                <div class="lsm-banner" role="status">
                    <span>You're offline. These are the shifts saved on this phone. ${updated}</span>
                    <button type="button" class="lsm-retry" data-lsm-retry>Try again</button>
                </div>
                ${body}
            </div>`;
    }

    // Fills `container` with the saved shifts. `onRetry` runs when Try again is tapped.
    async function renderSaved(container, onRetry) {
        container.classList.add('lsm');
        container.innerHTML = html(await load());
        container.querySelector('[data-lsm-retry]')?.addEventListener('click', onRetry);
    }

    // ---- the overlay over the live site

    async function showOffline() {
        if (!isNative() || document.getElementById(OVERLAY_ID)) {
            return;
        }
        const overlay = document.createElement('div');
        overlay.id = OVERLAY_ID;
        document.body.appendChild(overlay);
        await renderSaved(overlay, () => {
            if (navigator.onLine !== false) {
                location.reload();
            }
        });
    }

    function hideOffline() {
        document.getElementById(OVERLAY_ID)?.remove();
    }

    function start() {
        if (!isNative()) {
            return;
        }

        refresh();

        window.addEventListener('offline', showOffline);
        window.addEventListener('online', () => {
            if (document.getElementById(OVERLAY_ID)) {
                // The page underneath lost its circuit while we were away; start it afresh.
                location.reload();
            } else {
                refresh();
            }
        });

        // Back to the front: refresh, or show the saved copy if the signal went while it was hidden.
        document.addEventListener('visibilitychange', () => {
            if (document.visibilityState !== 'visible') {
                return;
            }
            if (navigator.onLine === false) {
                showOffline();
            } else {
                refresh();
            }
        });

        // Blazor gave up reconnecting and there's no network: the saved copy beats a spinner.
        document.getElementById('components-reconnect-modal')?.addEventListener('components-reconnect-state-changed', event => {
            if (event.detail?.state === 'failed' && navigator.onLine === false) {
                showOffline();
            }
        });

        if (navigator.onLine === false) {
            showOffline();
        }
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', start);
    } else {
        start();
    }

    return { isNative, refresh, load, clear, renderSaved, showOffline, hideOffline, storageKey: STORAGE_KEY };
})();
