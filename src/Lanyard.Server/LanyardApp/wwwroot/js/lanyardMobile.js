// lanyardMobile.js - the parts of the iPhone and Android apps (src/Lanyard.Mobile) that live on the
// site. The apps show the live site in a web view, so almost everything just works; this file adds
// the one thing that has to work without a server: seeing your own shifts with no signal.
//
// - Online and signed in: fetches /api/mobile/my-shifts on every page load and whenever the app comes
//   back to the front, and saves it on the phone (Capacitor Preferences), along with the company's
//   brand colour and the light/dark setting, so the offline screen looks like the app.
// - Offline: shows the saved copy over the page, laid out like My Shifts, with when it was last
//   updated. When the signal comes back it gets out of the way and Blazor reconnects as usual.
// - Signing out wipes the saved copy (PushSignOut.cs), so a shared phone never shows the last
//   person's shifts. A session that merely timed out keeps it, like notifications do: that's still
//   the owner's phone, and they're exactly the person who'll need it with no signal. The next person
//   to sign in replaces it on their first load.
//
// Read-only on purpose: nothing is ever queued to send later.
//
// Does nothing at all in a normal browser. The same file is bundled into the apps for their offline
// start page (offline.html), which calls lanyardMobile.renderSaved() directly.
window.lanyardMobile = (() => {
    const STORAGE_KEY = 'lanyard.savedShifts';
    const OVERLAY_ID = 'lanyard-saved-shifts';
    const ENDPOINT = '/api/mobile/my-shifts';
    const DEFAULT_WEEKS = 6;

    const capacitor = () => window.Capacitor;
    const isNative = () => {
        try {
            return !!capacitor()?.isNativePlatform?.();
        } catch {
            return false;
        }
    };
    // 'android' or 'ios' in the app, null in a browser.
    const platform = () => {
        try {
            return isNative() ? capacitor().getPlatform?.() ?? null : null;
        } catch {
            return null;
        }
    };
    const preferences = () => capacitor()?.Plugins?.Preferences;

    // ---- storage: Capacitor Preferences in the app (native storage, which outlives the web view's
    // own), localStorage otherwise (offline.html opened in a browser). The app's offline start page
    // reads it back on iPhone through the same plugin; on Android that page runs without plugins
    // and asks the app for it instead (nativeSavedCopy). Every call copes with failure; a missing copy
    // just means nothing to show.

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

    // Android's offline page: MainActivity answers a message on window.lanyardSavedShifts with the
    // saved copy (or "" for none). Only that page has the channel.
    function nativeSavedCopy() {
        const channel = window.lanyardSavedShifts;
        if (!channel?.postMessage) {
            return Promise.resolve(null);
        }
        return new Promise(resolve => {
            const timer = setTimeout(() => resolve(null), 3000);
            channel.onmessage = event => {
                clearTimeout(timer);
                resolve(typeof event.data === 'string' && event.data ? event.data : null);
            };
            channel.postMessage('get');
        });
    }

    async function load() {
        try {
            const prefs = preferences();
            const value = prefs
                ? (await prefs.get({ key: STORAGE_KEY }))?.value
                : (await nativeSavedCopy()) ?? localStorage.getItem(STORAGE_KEY);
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

    // The live page's look, kept with the shifts: the company's brand colour and whether the person
    // uses dark mode (the app's own switch, which can differ from the phone's).
    function currentLook() {
        const body = document.body;
        const brand = body ? getComputedStyle(body).getPropertyValue('--colorBrandBackground').trim() : '';
        const theme = body?.getAttribute('data-theme') || document.documentElement.getAttribute('data-theme');
        // The app only marks dark mode; once its stylesheet is in (brand colour set), no mark means light.
        return { brand: brand || null, theme: theme === 'dark' ? 'dark' : (theme === 'light' || brand ? 'light' : null) };
    }

    // The page's look once it's showing (the theme is applied a moment after load), else `fallback`.
    function lookOr(fallback) {
        const look = currentLook();
        return look.brand || look.theme ? look : (fallback ?? look);
    }

    // Keeps the saved look in step with the page (dark mode switched, company changed). Run when the
    // app goes to the background, by which time the theme has long been applied.
    async function saveLook() {
        const look = currentLook();
        if (!look.brand && !look.theme) {
            return;
        }
        const snapshot = await load();
        if (snapshot && JSON.stringify(snapshot.look) !== JSON.stringify(look)) {
            await save({ ...snapshot, look });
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
                // rather than the login page's HTML.
                const response = await fetch(ENDPOINT, {
                    credentials: 'same-origin',
                    redirect: 'manual',
                    cache: 'no-store',
                    headers: { Accept: 'application/json' }
                });

                if (response.status === 404) {
                    // The rota module is off where they work: nothing to keep.
                    await clear();
                    return;
                }

                if (!response.ok) {
                    // Signed out (timed out) or a server hiccup: keep the copy we have.
                    return;
                }

                const previous = await load();
                await save({ ...(await response.json()), look: lookOr(previous?.look) });
            } catch {
                // Offline or the server unreachable: keep the copy we have.
            } finally {
                refreshing = null;
            }
        })();

        return refreshing;
    }

    // Whether the server answers at all (Try again). A phone can be "online" on wifi with no
    // internet, and reloading then would swap the saved shifts for an error page.
    async function serverReachable() {
        if (navigator.onLine === false) {
            return false;
        }
        const controller = new AbortController();
        const timer = setTimeout(() => controller.abort(), 6000);
        try {
            const response = await fetch(ENDPOINT, { method: 'HEAD', credentials: 'same-origin', redirect: 'manual', cache: 'no-store', signal: controller.signal });
            return response.type === 'opaqueredirect' || response.status > 0;
        } catch {
            return false;
        } finally {
            clearTimeout(timer);
        }
    }

    // ---- rendering (shared with the app's offline.html). Mirrors MyShiftsList.razor, MyShiftRow.razor and their CSS,
    // with Fluent's colours written out, since nothing of the app's stylesheet is available offline.

    const escape = text => String(text ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
    const isColour = value => typeof value === 'string' && /^(#[0-9a-f]{3,8}|rgba?\([\d\s.,%]+\))$/i.test(value.trim());

    const pad = n => String(n).padStart(2, '0');
    const dateKey = d => `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`;

    // Monday of the phone's current week, as yyyy-MM-dd (the rota's weeks start on Monday).
    function weekStartKey(offsetWeeks) {
        const d = new Date();
        d.setHours(12, 0, 0, 0);
        d.setDate(d.getDate() - ((d.getDay() + 6) % 7) + offsetWeeks * 7);
        return dateKey(d);
    }

    const hours = value => `${Math.round(Number(value || 0) * 100) / 100} h`;

    const STYLE = `
        .lsm { --lsm-brand: #0f6cbd; --lsm-bg: #ffffff; --lsm-fg1: #242424; --lsm-fg3: #616161; --lsm-stroke: #d1d1d1;
               --lsm-note-bg: #fff9f5; --lsm-note-border: #fdcfb4; --lsm-note-icon: #bc4b09;
               position: fixed; inset: 0; z-index: 100000; margin: 0; width: 100%; height: 100%; max-width: none; max-height: none; border: 0;
               overflow-y: auto; -webkit-overflow-scrolling: touch; background: var(--lsm-bg); color: var(--lsm-fg1);
               font-family: "Segoe UI Variable", "Segoe UI", -apple-system, BlinkMacSystemFont, Roboto, "Helvetica Neue", sans-serif;
               font-size: 14px; line-height: 1.43; padding: max(20px, env(safe-area-inset-top)) 16px max(24px, env(safe-area-inset-bottom)); box-sizing: border-box; }
        .lsm::backdrop { background: transparent; }
        .lsm.lsm-dark { --lsm-brand: #2886de; --lsm-bg: #292929; --lsm-fg1: #ffffff; --lsm-fg3: #adadad; --lsm-stroke: #666666;
                        --lsm-note-bg: #333333; --lsm-note-border: #4d4d4d; --lsm-note-icon: #f6a46b; color-scheme: dark; }
        .lsm * { box-sizing: border-box; }
        .lsm-page { max-width: 720px; margin: 0 auto; display: flex; flex-direction: column; gap: 16px; }
        .lsm-title { font-size: 28px; line-height: 36px; font-weight: 600; margin: 0; outline: none; }
        .lsm-note { display: flex; align-items: flex-start; gap: 8px; padding: 8px 12px; border: 1px solid var(--lsm-note-border);
                    border-radius: 4px; background: var(--lsm-note-bg); }
        .lsm-note svg { flex: none; margin-top: 1px; color: var(--lsm-note-icon); }
        .lsm-note-body { flex: 1; min-width: 0; }
        .lsm-note-title { font-weight: 600; }
        .lsm-note-status { margin-top: 4px; color: var(--lsm-fg3); }
        .lsm-note-status:empty { display: none; }
        .lsm-button { flex: none; align-self: center; height: 32px; padding: 0 12px; border: 1px solid var(--lsm-stroke); border-radius: 4px;
                      background: var(--lsm-bg); color: var(--lsm-fg1); font: inherit; font-weight: 600; cursor: pointer; }
        .lsm-button:disabled { opacity: .6; }
        .lsm-button:focus { outline: none; }
        .lsm-button:focus-visible { outline: 2px solid var(--lsm-fg1); outline-offset: 1px; }
        .lsm-shifts { display: flex; flex-direction: column; gap: 20px; }
        .lsm-week { display: flex; flex-direction: column; gap: 8px; }
        .lsm-week-header { display: flex; align-items: baseline; justify-content: space-between; gap: 8px; }
        .lsm-week-label { font-size: 20px; line-height: 28px; font-weight: 600; }
        .lsm-week-hours, .lsm-weekday, .lsm-month, .lsm-meta { color: var(--lsm-fg3); }
        .lsm-shift { display: flex; align-items: stretch; gap: 14px; padding: 10px 12px; border-left: 5px solid var(--c); border-radius: 6px;
                     background: color-mix(in srgb, var(--c) 9%, transparent); }
        .lsm-shift.is-today { box-shadow: 0 0 0 2px color-mix(in srgb, var(--c) 60%, transparent); }
        .lsm-day { display: flex; flex-direction: column; align-items: center; justify-content: center; min-width: 44px; line-height: 1.1; }
        .lsm-weekday, .lsm-month { font-size: 12px; }
        .lsm-date { font-size: 1.4rem; font-weight: 700; }
        .lsm-details { display: flex; flex-direction: column; gap: 2px; min-width: 0; }
        .lsm-time { display: flex; align-items: center; gap: 8px; font-weight: 600; font-size: 1.05rem; font-variant-numeric: tabular-nums; }
        .lsm-badge { display: inline-flex; align-items: center; height: 20px; padding: 0 6px; border-radius: 10px; background: var(--lsm-brand);
                     color: #fff; font-size: 12px; font-weight: 600; }
        .lsm-meta { font-size: 0.85rem; overflow-wrap: anywhere; }
        .lsm-empty { padding: 12px; border: 1px solid var(--lsm-stroke); border-radius: 8px; }
        .lsm-empty strong { display: block; margin-bottom: 4px; }`;

    // Fluent's "cloud off" icon (regular).
    const CLOUD_OFF = '<svg width="20" height="20" viewBox="0 0 16 16" fill="currentColor" aria-hidden="true"><path d="m12.25 12.96 1.9 1.9a.5.5 0 0 0 .7-.71l-13-13a.5.5 0 1 0-.7.7l3.3 3.3c-.22.42-.36.88-.42 1.36A3.25 3.25 0 0 0 4.25 13h7.5c.17 0 .34-.01.5-.04ZM11.3 12H4.25a2.25 2.25 0 0 1 0-4.5h.25A.5.5 0 0 0 5 7a3 3 0 0 1 .2-1.09L11.3 12ZM14 9.75c0 .6-.23 1.13-.6 1.53l.7.7a3.24 3.24 0 0 0-2.13-5.47 4 4 0 0 0-6.18-2.84l.72.72A3 3 0 0 1 11 7c0 .29.22.51.5.51h.25c1.24 0 2.25 1 2.25 2.25Z"/></svg>';

    function weekLabel(weekStart, fallback) {
        if (weekStart === weekStartKey(0)) {
            return 'This week';
        }
        return weekStart === weekStartKey(1) ? 'Next week' : fallback;
    }

    function shiftsHtml(snapshot) {
        const weeks = snapshot?.weeksAhead ?? DEFAULT_WEEKS;

        if (!snapshot) {
            return `<div class="lsm-empty"><strong>No shifts saved yet</strong>Open Lanyard once while you have signal and your shifts for the next ${escape(weeks)} weeks will be kept on this phone.</div>`;
        }

        // Shifts that have finished drop off, but one under way (an overnight shift) stays.
        const now = Date.now();
        const shifts = snapshot.shifts.filter(s => !s.endUtc || new Date(s.endUtc).getTime() > now);

        if (shifts.length === 0) {
            return `<div class="lsm-empty"><strong>No shifts yet</strong>You have no published shifts in the next ${escape(weeks)} weeks.</div>`;
        }

        const dark = snapshot.look?.theme === 'dark';
        const today = dateKey(new Date());
        const groups = [];
        for (const shift of shifts) {
            const last = groups[groups.length - 1];
            if (last && last.weekStart === shift.weekStart) {
                last.shifts.push(shift);
            } else {
                groups.push({ weekStart: shift.weekStart, label: shift.weekOfLabel, shifts: [shift] });
            }
        }

        return `<div class="lsm-shifts">${groups.map(group => `
            <section class="lsm-week">
                <div class="lsm-week-header">
                    <span class="lsm-week-label">${escape(weekLabel(group.weekStart, group.label))}</span>
                    <span class="lsm-week-hours">${escape(hours(group.shifts.reduce((sum, s) => sum + Number(s.paidHours || 0), 0)))}</span>
                </div>
                ${group.shifts.map(s => {
                    const colour = dark ? s.colourDark : s.colourLight;
                    const isToday = s.date === today;
                    const meta = `${escape(s.position)} at ${escape(s.location)}${s.breakMinutes > 0 ? ` · ${escape(s.breakMinutes)} min break` : ''}`;
                    return `
                <div class="lsm-shift${isToday ? ' is-today' : ''}" style="--c: ${isColour(colour) ? colour : '#8a8886'}">
                    <div class="lsm-day">
                        <span class="lsm-weekday">${escape(s.weekday)}</span>
                        <span class="lsm-date">${escape(s.day)}</span>
                        <span class="lsm-month">${escape(s.month)}</span>
                    </div>
                    <div class="lsm-details">
                        <div class="lsm-time">${escape(s.timeRange)}${isToday ? ' <span class="lsm-badge">Today</span>' : ''}</div>
                        <div class="lsm-meta">${meta}</div>
                    </div>
                </div>`;
                }).join('')}
            </section>`).join('')}</div>`;
    }

    function html(snapshot) {
        const updated = snapshot?.fetchedLabel ? ` Last updated ${escape(snapshot.fetchedLabel)}.` : '';
        return `<style>${STYLE}</style>
            <div class="lsm-page" role="main">
                <h1 class="lsm-title" tabindex="-1" autofocus>My shifts</h1>
                <div class="lsm-note" role="status">
                    ${CLOUD_OFF}
                    <div class="lsm-note-body">
                        <div><span class="lsm-note-title">You're offline.</span> These are the shifts saved on this phone.${updated}</div>
                        <div class="lsm-note-status" data-lsm-status></div>
                    </div>
                    <button type="button" class="lsm-button" data-lsm-retry>Try again</button>
                </div>
                ${shiftsHtml(snapshot)}
            </div>`;
    }

    // The iPhone app draws under the status bar (see App.razor's lanyard-ios-app styles), so the
    // clock and battery sit on whatever is at the top of the page: white text on the site's brand
    // header, dark text on the light saved-shifts screen. ('DARK' is Capacitor's name for the style
    // meant for dark backgrounds, i.e. light text.)
    // Only for app builds the site draws edge to edge (App.razor's lanyard-ios-app class): older
    // builds keep iOS's white margin at the top, where white text would vanish.
    function statusBarText(light) {
        if (platform() !== 'ios' || !document.documentElement.classList.contains('lanyard-ios-app')) {
            return;
        }
        try {
            capacitor().Plugins?.StatusBar?.setStyle?.({ style: light ? 'DARK' : 'LIGHT' })?.catch?.(() => {});
        } catch {
            // An app build without the plugin keeps the system's choice.
        }
    }

    // Both looks' phone headers are the brand colour, so the clock over them is white - or dark, in
    // the new look, when the brand is pale enough that it puts dark text on it (--ly-on-accent).
    function statusBarForPage() {
        const newLook = document.documentElement.dataset.look === 'new';
        const onAccent = getComputedStyle(document.documentElement).getPropertyValue('--ly-on-accent').trim().toLowerCase();
        statusBarText(!newLook || onAccent === '' || onAccent === '#ffffff');
    }

    function applyLook(container, look) {
        const dark = look?.theme ? look.theme === 'dark' : window.matchMedia?.('(prefers-color-scheme: dark)').matches;
        container.classList.toggle('lsm-dark', !!dark);
        statusBarText(!!dark);
        if (isColour(look?.brand)) {
            container.style.setProperty('--lsm-brand', look.brand);
        }
    }

    // Fills `container` with the saved shifts. `onRetry(setStatus)` runs when Try again is tapped.
    // `look` overrides the saved one (the live page's, when shown over it).
    async function renderSaved(container, onRetry, look) {
        const snapshot = await load();
        if (snapshot && look) {
            snapshot.look = look;
        }
        container.classList.add('lsm');
        applyLook(container, look ?? snapshot?.look);
        container.innerHTML = html(snapshot);

        const button = container.querySelector('[data-lsm-retry]');
        const status = container.querySelector('[data-lsm-status]');
        button?.addEventListener('click', async () => {
            button.disabled = true;
            status.textContent = 'Checking…';
            try {
                await onRetry(text => { status.textContent = text; });
            } finally {
                button.disabled = false;
            }
        });
    }

    // ---- the overlay over the live site. A modal <dialog>, so it sits in the top layer above
    // Blazor's reconnect dialog (also modal) and stays usable while that one is open.

    const overlay = () => document.getElementById(OVERLAY_ID);

    function raiseOverlay() {
        const dialog = overlay();
        if (dialog?.open) {
            // The most recently shown modal is the one on top, so show ours again.
            dialog.close();
            dialog.showModal();
        }
    }

    async function showOffline() {
        if (!isNative() || overlay()) {
            return;
        }
        const dialog = document.createElement('dialog');
        dialog.id = OVERLAY_ID;
        dialog.setAttribute('aria-label', 'My shifts (saved on this phone)');
        dialog.addEventListener('cancel', event => event.preventDefault()); // Back/Esc can't reveal a dead page.
        document.body.appendChild(dialog);
        await renderSaved(dialog, async setStatus => {
            if (await serverReachable()) {
                setStatus('');
                hideOffline();
            } else {
                setStatus(navigator.onLine === false ? 'Still no signal.' : "Still can't reach Lanyard.");
            }
        }, (look => (look.brand || look.theme ? look : undefined))(currentLook()));
        if (overlay() === dialog) {
            dialog.showModal();
        }
    }

    function hideOffline() {
        statusBarForPage();
        const dialog = overlay();
        if (dialog) {
            dialog.close();
            dialog.remove();
        }
    }

    // ---- Lanyard links (emails, chat, notifications) opened from outside the app. The app opens on
    // the site's home page, so go to the page the link was for. Only links to this site. API links
    // (calendar feeds, file downloads) aren't pages: Android sends them here too, as it can't leave
    // them out of the app's links, so they go on to the browser, which knows what to do with them.
    function openLink(url) {
        try {
            const target = new URL(url);
            if (target.origin !== location.origin || target.href === location.href) {
                return;
            }
            if (target.pathname.startsWith('/api/')) {
                capacitor()?.Plugins?.Browser?.open({ url: target.href });
                return;
            }
            location.assign(target.href);
        } catch {
            // Not a URL we can open.
        }
    }

    async function followLaunchLink() {
        const app = capacitor()?.Plugins?.App;
        if (!app) {
            return;
        }
        app.addListener?.('appUrlOpen', event => openLink(event?.url));

        // A link that started the app: once per launch, not on every page after it.
        try {
            if (sessionStorage.getItem('lanyard.launchLinkFollowed')) {
                return;
            }
            sessionStorage.setItem('lanyard.launchLinkFollowed', '1');
            const launch = await app.getLaunchUrl?.();
            if (launch?.url) {
                openLink(launch.url);
            }
        } catch {
            // Nothing to follow.
        }
    }

    // ---- The shortcuts under the app's icon (hold the icon down). The site sets them from the
    // person's tabs (lanyardShell.js, AppTouches.cs), each with its page's address as its id. A tap
    // on one arrives here, whichever page the app happens to be on, and the phone keeps it until
    // this is listening, so one that started the app isn't lost. Only an address inside Lanyard is
    // followed.
    const sitePath = /^\/(?!\/)[A-Za-z0-9/_-]{0,119}$/;

    function followShortcuts() {
        try {
            capacitor()?.Plugins?.AppShortcuts?.addListener?.('click', event => {
                const id = event?.shortcutId;
                if (typeof id === 'string' && sitePath.test(id)) {
                    openLink(location.origin + id);
                }
            });
        } catch {
            // An app from before shortcuts: nothing to follow.
        }
    }

    // The number on the app's icon (lanyardShell.js) is the signed-in person's. Signing out takes it
    // off, but a session can also end with the app closed, or from somewhere else; either way the
    // app next opens on the sign-in page, with nobody to count for.
    function clearCountWhenSignedOut() {
        if (location.pathname !== '/login' && !location.pathname.startsWith('/login/')) {
            return;
        }
        try {
            capacitor()?.Plugins?.Badge?.clear?.()?.catch?.(() => { });
        } catch {
            // An app from before the count: nothing to clear.
        }
    }

    // Follows the page's theme from when bootCloak.js reveals it, and again whenever it's switched.
    // The offline screen sets its own while it's up.
    function keepClockReadable() {
        const root = document.documentElement;
        const update = () => {
            if (!root.hasAttribute('data-app-booting') && !overlay()) {
                statusBarForPage();
            }
        };
        const watch = new MutationObserver(update);
        watch.observe(root, { attributes: true, attributeFilter: ['data-app-booting'] });
        watch.observe(document.body, { attributes: true, attributeFilter: ['data-theme'] });
        update();
    }

    function start() {
        // offline.html drives the screen itself; the live-site behaviour below is for the site.
        if (!isNative() || window.lanyardMobileOfflinePage) {
            return;
        }

        followLaunchLink();
        followShortcuts();
        clearCountWhenSignedOut();
        keepClockReadable();
        refresh();
        window.addEventListener('load', () => setTimeout(saveLook, 2000));

        window.addEventListener('offline', showOffline);

        // Signal back: get out of the way. Blazor reconnects (or reloads) by itself, so anything
        // half-typed on the page survives a short drop.
        window.addEventListener('online', () => {
            hideOffline();
            refresh();
        });

        // Back to the front: refresh, or show the saved copy if the signal went while it was hidden.
        document.addEventListener('visibilitychange', () => {
            if (document.visibilityState !== 'visible') {
                saveLook();
                return;
            }
            if (navigator.onLine === false) {
                showOffline();
            } else {
                refresh();
            }
        });

        // Blazor's reconnect dialog opening (it waits a few seconds after the connection drops)
        // while we're offline: keep the saved shifts on top of it.
        const reconnectDialog = document.getElementById('components-reconnect-modal');
        if (reconnectDialog) {
            new MutationObserver(() => {
                if (!reconnectDialog.open) {
                    return;
                }
                if (overlay()) {
                    raiseOverlay();
                } else if (navigator.onLine === false) {
                    showOffline();
                }
            }).observe(reconnectDialog, { attributes: true, attributeFilter: ['open'] });
        }

        if (navigator.onLine === false) {
            showOffline();
        }
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', start);
    } else {
        start();
    }

    return { isNative, platform, refresh, load, clear, renderSaved, showOffline, hideOffline, storageKey: STORAGE_KEY };
})();
