// A kiosk screen staff sign in on (KioskSignInShell.razor). Everything here has to work with no
// server: it covers the screen when the connection drops, because names could otherwise stay up for
// as long as the network is down, and it hides the screen when nobody has used it for the time chosen.
// The server does its own counting and ends the sign-in itself; this only ever hides more, never less.

const SeenEveryMs = 2000;
const GiveUpOnAnswerMs = 4000;   // an unanswered call may have gone down with the connection
const CoverAfterMs = 7000;       // since the last answer, so about five seconds of no connection
const LostAfterMs = 30000;        // no answer for this long, and the page's own connection may never come back
const TryServerEveryMs = 10000;
const WarnMs = 10000;
const NamesUpForMs = 30000;
const CodeUpForMs = 90000;        // long enough to find a phone, as scanning never touches the screen
const ReportUseEveryMs = 1000;
const WarningGoesAfterMs = 600;  // from the press, so it's still there to take the click

let stopRunning = null;

export function start(root, page) {
    stop();

    const cover = root.querySelector('.ks-cover');
    const inZone = options => new Intl.DateTimeFormat('en-GB', { timeZone: root.dataset.zone, ...options });
    const clocks = {
        time: inZone({ hour: '2-digit', minute: '2-digit' }),
        date: inZone({ weekday: 'long', day: 'numeric', month: 'long' })
    };

    let lastAnswer = Date.now();
    let askedAt = 0;
    let waiting = false;
    let lastUsed = Date.now();
    let reportedUse = 0;
    let useToReport = false;
    let session = null;
    let ends = null;
    let timeUpAsked = 0;
    let pointer = '';
    let warningUntil = 0;
    let triedServer = 0;
    let serverAnswered = 0;

    // Blazor's calls throw straight away when it knows it's disconnected, and may never answer when it doesn't.
    async function call(method) {
        try {
            const answer = await page.invokeMethodAsync(method);
            lastAnswer = Date.now();
            return { answer };
        } catch {
            return null;
        }
    }

    const warningIsUp = () => root.querySelector('.ks-idle:not([hidden])') !== null;

    function used(event) {
        // The browser sends a move when something appears under a mouse nobody is touching.
        if (event.type === 'pointermove') {
            const at = `${event.screenX},${event.screenY}`;
            if (at === pointer) return;
            pointer = at;
            // On the way to press Stay signed in: it mustn't go, or the press lands on what's under it.
            if (warningIsUp()) return;
        }

        // No touchscreen or mouse here, so whatever this is, it isn't somebody using it.
        if (root.querySelector('.ks-in[data-ends]')) return;

        // Too late: it's already being signed out.
        if (root.hasAttribute('data-over')) return;

        if (warningIsUp()) warningUntil = Date.now() + WarningGoesAfterMs;
        lastUsed = Date.now();
        useToReport = true;
        tick();
    }

    async function askSeen(now) {
        waiting = true;
        askedAt = now;
        const asked = now;
        const done = await call('Seen');
        if (askedAt === asked) waiting = false;
        // The page was brought up to date before this answer was sent, so it's safe to look at.
        if (done && cover.open) cover.close();
    }

    // Blazor reconnects by itself, but not when its side of the page has failed on the server: then the
    // cover would stay up for good. The server answering twice in a row while the page can't is a sign of that.
    async function reloadIfLost(now) {
        triedServer = now;
        const unanswered = lastAnswer;
        let ok = false;
        try {
            ok = (await fetch(location.href, { cache: 'no-store', signal: AbortSignal.timeout(TryServerEveryMs / 2) })).ok;
        } catch {
            // Still no network.
        }

        serverAnswered = ok && lastAnswer === unanswered ? serverAnswered + 1 : 0;
        if (serverAnswered >= 2 && stopRunning) location.reload();
    }

    async function timeUp(now) {
        timeUpAsked = now;
        root.setAttribute('data-over', '');
        const asked = session;
        const done = await call('TimeUp');
        if (!done || session !== asked) return;

        if (done.answer !== null) {
            // The server heard of a use this page didn't count.
            const idle = root.querySelector('.ks-in[data-session]');
            if (idle) lastUsed = Date.now() - (idle.dataset.idleSeconds * 1000 - done.answer * 1000);
        }

        root.removeAttribute('data-over');
    }

    function tick() {
        const now = Date.now();

        for (const clock of root.querySelectorAll('[data-ks-clock]')) {
            const text = clocks[clock.dataset.ksClock].format(now);
            if (clock.textContent !== text) clock.textContent = text;
        }

        if (now - askedAt >= (waiting ? GiveUpOnAnswerMs : SeenEveryMs)) askSeen(now);
        if (now - lastAnswer > CoverAfterMs && !cover.open) cover.showModal();
        if (now - lastAnswer <= LostAfterMs) serverAnswered = 0;
        else if (now - triedServer >= TryServerEveryMs) reloadIfLost(now);

        // Chosen widgets can be there with nobody signed in.
        const signedIn = root.querySelector('.ks-in[data-session]');
        const number = signedIn?.dataset.session ?? null;

        if (number !== session) {
            session = number;
            lastUsed = now;
            timeUpAsked = 0;
            useToReport = false;
            root.removeAttribute('data-over');
        }

        // With no touchscreen or mouse the server says when it ends, which the phone can put off.
        if ((signedIn?.dataset.ends ?? null) !== ends) {
            ends = signedIn?.dataset.ends ?? null;
            if (signedIn && ends) lastUsed = now - (signedIn.dataset.idleSeconds * 1000 - signedIn.dataset.leftMs);
            timeUpAsked = 0;
        }

        if (!signedIn) {
            // It may have been counting down when they were signed out.
            warningUntil = 0;
            const over = root.querySelector('.ks-idle');
            if (over) over.hidden = true;

            const dialog = root.querySelector('.ks-dialog');
            if (dialog && now - lastUsed > (dialog.querySelector('.ks-qr') ? CodeUpForMs : NamesUpForMs)) {
                lastUsed = now;
                call('StopSigningIn');
            }
            return;
        }

        const left = signedIn.dataset.idleSeconds * 1000 - (now - lastUsed);
        const warning = signedIn.querySelector('.ks-idle');
        warning.hidden = (left > WarnMs && now > warningUntil) || left <= 0;

        if (!warning.hidden && left <= WarnMs) {
            const seconds = Math.ceil(left / 1000);
            warning.querySelector('[data-seconds]').textContent = seconds === 1 ? '1 second' : `${seconds} seconds`;
        }

        if (left <= 0) {
            if (now - timeUpAsked > GiveUpOnAnswerMs) timeUp(now);
        } else if (useToReport && now - reportedUse >= ReportUseEveryMs) {
            useToReport = false;
            reportedUse = now;
            call('Touched');
        }
    }

    // Escape mustn't take the cover off.
    const keepCover = event => event.preventDefault();
    const uses = ['pointerdown', 'pointermove', 'keydown', 'wheel', 'touchmove'];

    cover.addEventListener('cancel', keepCover);
    // The cover can close with Escape twice over in Chromium, whatever cancel says.
    const reopen = () => { if (Date.now() - lastAnswer > CoverAfterMs) cover.showModal(); };
    cover.addEventListener('close', reopen);
    for (const use of uses) document.addEventListener(use, used, { capture: true, passive: true });

    const timer = setInterval(tick, 250);
    tick();

    stopRunning = () => {
        clearInterval(timer);
        cover.removeEventListener('cancel', keepCover);
        cover.removeEventListener('close', reopen);
        for (const use of uses) document.removeEventListener(use, used, { capture: true });
        if (cover.open) cover.close();
    };
}

export function stop() {
    stopRunning?.();
    stopRunning = null;
}
