// lyMessages.js
// The messages at the bottom of the page in the new look (LyMessages.razor): "Saved.", "Couldn't
// save the shift". They share the Undo toast's pill and its place, and stack above it.
//
// Drawn here and not by Blazor because they move. A modal dialog makes everything outside itself
// inert, so a message could be seen but not closed, and a screen reader wouldn't hear it. While a
// dialog is open the messages sit inside it. They are a popover, which puts them above the dialog
// and measures their place from the window wherever they are in the page.

const TICK = 150;
const MOST = 4;
const GAP = 8;

// After a tap, a touch screen counts as resting on the message until something else is tapped.
const canHover = matchMedia('(hover: hover)');

// Buttons a page keeps along the bottom of the screen. Another one says so with data-ly-bottom-bar.
// The save bar and the small music player are the Undo toast's business, and it is measured.
const BARS = '.composer, .fluent-wizard-buttons, .announce-actions, .staff-bulk-actions, .files-undo, .files-uploads, [data-ly-bottom-bar]';

let server = null;
let icons = {};
let host = null;
let list = null;
let polite = null;
let assertive = null;
let clock = 0;
let ticked = 0;
let cameFrom = null;
let watcher = null;

// id -> how many times it had happened when it was last read.
const read = new Map();

// id -> { element, text, tone, left }. left is null for one that stays until it's closed.
const shown = new Map();

// What is being read out: { line, where, at }.
const said = new Set();

export function attach(reference, items, paths) {
    server = reference;
    icons = paths;

    // Left from before the page was picked up again: they stay on screen, but the numbers start over.
    for (const [id, message] of [...shown]) {
        if (typeof id === 'number') {
            shown.delete(id);
            shown.set(`before-${id}-${Date.now()}`, message);
        }
    }

    build();
    watcher?.disconnect();
    read.clear();
    watcher = new MutationObserver(() => take(items));
    watcher.observe(items, { childList: true, subtree: true, attributes: true, attributeFilter: ['data-times'] });
    take(items);
}

export function detach(reference) {
    // The next page's shell may have attached already.
    if (reference?._id !== undefined && server?._id !== undefined && reference._id !== server._id) {
        return;
    }

    server = null;
    watcher?.disconnect();
    watcher = null;
    read.clear();
    clearInterval(clock);
    clock = 0;
    shown.clear();
    host?.remove();
    host = null;
}

// The server's list, against what has been read from it: a new line is a new message, and one whose
// number has gone up is the same problem again, whether or not the first is still on screen.
function take(items) {
    const there = new Set();

    for (const item of items.children) {
        const id = Number(item.dataset.id);
        const times = Number(item.dataset.times);
        const before = read.get(id);
        there.add(id);
        read.set(id, times);

        if (before === times) {
            continue;
        }

        if (shown.has(id)) {
            repeat(shown.get(id));
        } else {
            show(id, item.dataset.tone, item.textContent, item.dataset.lifetime ? Number(item.dataset.lifetime) : null);
        }
    }

    for (const id of [...read.keys()]) {
        if (!there.has(id)) {
            read.delete(id);
        }
    }
}

export function show(id, tone, text, lifetime) {
    build();

    const element = document.createElement('div');
    element.className = `ly-message ly-message--${tone} is-new`;
    // Once each: moving into a dialog, or out of it, would play them again.
    element.addEventListener('animationend', () => element.classList.remove('is-new', 'is-repeated'));
    element.append(icon(tone));

    const words = document.createElement('span');
    words.className = 'ly-message-text';
    words.textContent = text;
    element.append(words);

    const message = { element, text, tone, left: lifetime ?? null };

    if (tone === 'error' || tone === 'warning') {
        const close = document.createElement('button');
        close.type = 'button';
        close.className = 'ly-message-close';
        close.title = 'Close';
        close.setAttribute('aria-label', `Close message: ${text}`);
        close.append(icon('close'));
        close.addEventListener('click', () => remove(message));
        element.append(close);
    }

    shown.set(id, message);
    list.append(element);
    makeRoom();

    if (!clock) {
        ticked = performance.now();
        clock = setInterval(tick, TICK);
    }

    settle();
    list.scrollTop = list.scrollHeight;
    say(message);
}

// The same problem again while it's still up: it nods, and is read out again.
function repeat(message) {
    if (message.left !== null) {
        message.left = Math.max(message.left, 6000);
    }

    message.element.scrollIntoView({ block: 'nearest' });
    message.element.classList.remove('is-new', 'is-repeated');
    void message.element.offsetWidth;
    message.element.classList.add('is-repeated');
    say(message);
}

function build() {
    if (host) {
        return;
    }

    host = document.createElement('div');
    host.className = 'ly-messages';
    host.setAttribute('popover', 'manual');

    // Always there before the words arrive, or a screen reader doesn't hear them. Only an error
    // interrupts; "Saved." waits its turn.
    polite = region('polite');
    assertive = region('assertive');
    list = document.createElement('div');
    list.className = 'ly-messages-list';
    host.append(polite, assertive, list);

    // To the dialog it sits in, a press on a message isn't a press on the dialog, nor beside it.
    for (const name of ['pointerdown', 'mousedown', 'click']) {
        host.addEventListener(name, event => event.stopPropagation());
    }

    // Escape on a message's button closes the message, not the dialog it sits in.
    host.addEventListener('keydown', event => {
        if (event.key === 'Escape') {
            const message = [...shown.values()].find(x => x.element.contains(event.target));

            if (message) {
                event.preventDefault();
                event.stopPropagation();
                remove(message);
            }
        }
    });

    host.addEventListener('focusin', event => {
        if (!host.contains(event.relatedTarget)) {
            cameFrom = event.relatedTarget;
        }
    });

    document.body.append(host);
}

function region(politeness) {
    const element = document.createElement('div');
    element.className = 'ly-sr-only';
    element.setAttribute('aria-live', politeness);
    return element;
}

function icon(name) {
    const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    svg.setAttribute('class', 'ly-icon');
    svg.setAttribute('width', '16');
    svg.setAttribute('height', '16');
    svg.setAttribute('viewBox', '0 0 24 24');
    svg.setAttribute('stroke-width', '1.75');
    svg.setAttribute('aria-hidden', 'true');
    svg.setAttribute('focusable', 'false');
    // The app's own icon paths (LyIcons.cs), never anything a person typed.
    svg.innerHTML = icons[name] ?? '';
    return svg;
}

// A line each, so two at once are both read, and gone again so nobody comes across them later.
function say(message) {
    const line = document.createElement('div');
    line.textContent = message.text;
    const entry = { line, where: message.tone === 'error' ? assertive : polite, at: performance.now() };
    said.add(entry);
    setTimeout(() => entry.where.append(line), 120);
    setTimeout(() => {
        line.remove();
        said.delete(entry);
    }, 4000);
}

// "Saved." usually arrives as its dialog closes. Words that move with the messages aren't read out,
// so the ones that have only just arrived arrive again.
function sayAgain() {
    for (const entry of said) {
        if (entry.line.isConnected && performance.now() - entry.at < 1500) {
            entry.line.remove();
            setTimeout(() => said.has(entry) && entry.where.append(entry.line), 120);
        }
    }
}

function remove(message) {
    const id = [...shown].find(([, x]) => x === message)?.[0];
    const times = read.get(id) ?? 1;

    if (id === undefined) {
        return;
    }

    const hadFocus = message.element.contains(document.activeElement);
    const next = message.element.nextElementSibling ?? message.element.previousElementSibling;
    shown.delete(id);
    message.element.remove();

    if (hadFocus) {
        const to = next?.querySelector('.ly-message-close')
            ?? (cameFrom?.isConnected ? cameFrom : null)
            ?? document.getElementById('main-content');
        to?.focus({ preventScroll: true });

        // In a dialog, what had focus is often inside the dialog's own shadow, where it can't be
        // seen from here. The dialog itself, then, so Tab carries on from there.
        const dialog = openDialog();

        if (dialog && !dialog.contains(document.activeElement)) {
            const inner = dialog.tagName === 'DIALOG' ? dialog : dialog.shadowRoot.querySelector('dialog');
            inner.tabIndex = -1;
            inner.focus({ preventScroll: true });
        }
    }

    if (typeof id === 'number') {
        server?.invokeMethodAsync('Closed', id, times).catch(() => { });
    }

    if (shown.size === 0) {
        clearInterval(clock);
        clock = 0;
        if (host.hidePopover && host.matches(':popover-open')) {
            host.hidePopover();
        }
    }
}

// More than a few at once: the oldest that would have gone by itself goes. Errors all stay.
function makeRoom() {
    while (shown.size > MOST) {
        const oldest = [...shown.values()].slice(0, -1).find(x => x.left !== null);

        if (!oldest) {
            return;
        }

        remove(oldest);
    }
}

function tick() {
    const now = performance.now();
    // A page left in the background may not have been counting at all.
    const gone = Math.min(now - ticked, 3 * TICK);
    ticked = now;

    // Time doesn't run out while someone is reading it, or is in another window. Focus counts when it's
    // the keyboard's: after a click on Close it is on the next message, where nobody put it.
    if (!document.hidden && !(canHover.matches && host.matches(':hover')) && !host.querySelector(':focus-visible')) {
        for (const message of [...shown.values()]) {
            if (message.left !== null && (message.left -= gone) <= 0) {
                remove(message);
            }
        }
    }

    if (shown.size > 0) {
        settle();
    }
}

// Fluent's dialogs keep the real <dialog> inside themselves; ours are the element. The last one in
// the page is the one on top. The "Reconnecting" strip isn't somewhere to put a message.
function openDialog() {
    const open = [...document.querySelectorAll('fluent-dialog, fluent-drawer, dialog:not(.ly-reconnect)')]
        .filter(x => (x.tagName === 'DIALOG' ? x : x.shadowRoot?.querySelector('dialog'))?.matches(':modal'));

    return open.at(-1) ?? null;
}

// Puts the messages where they can be reached, and above whatever is along the bottom there.
function settle() {
    const dialog = openDialog();
    const parent = dialog ?? document.body;

    if (host.parentNode !== parent) {
        const focused = host.contains(document.activeElement) ? document.activeElement : null;
        parent.append(host);
        // It takes them with it as it closes. The tick would bring them back, but a blink later.
        (dialog?.shadowRoot?.querySelector('dialog') ?? dialog)?.addEventListener('close', () => {
            if (shown.size > 0) {
                settle();
            }
        }, { once: true });
        sayAgain();
        focused?.focus({ preventScroll: true });
    }

    if (host.showPopover && !host.matches(':popover-open')) {
        host.showPopover();
    }

    const main = document.querySelector('.ly-main')?.getBoundingClientRect();
    const view = window.visualViewport;
    const height = window.innerHeight;
    // An on-screen keyboard covers the bottom of the window on an iPhone without making it shorter.
    const covered = view ? Math.max(0, height - view.offsetTop - view.height) : 0;
    let bottom = 20;

    const undoPlace = document.querySelector('.ly-undo-region');

    if (undoPlace) {
        const undo = undoPlace.querySelector('.ly-undo');
        bottom = undo ? height - undoPlace.getBoundingClientRect().top + GAP : height - undoPlace.getBoundingClientRect().bottom;
    }

    if (!dialog) {
        bottom = clearOfBars(bottom, height, main);
    }

    if (covered > 60) {
        bottom = Math.max(bottom, covered + GAP);
    }

    if (dialog) {
        bottom = clearOfButtons(dialog, bottom, height);
    }

    host.style.setProperty('--_left', `${main?.width ? main.left : 0}px`);
    host.style.setProperty('--_width', `${main?.width || document.documentElement.clientWidth}px`);
    // The sign-in and set-up pages have no bar along the bottom to keep it off the phone's own.
    host.style.setProperty('--_bottom', undoPlace || bottom > 20 ? `${Math.round(bottom)}px` : 'calc(20px + var(--ly-safe-bottom, 0px))');
}

// Only a bar that is at the bottom now, and in the middle, where the messages are: some of them
// scroll with the page, and the uploads list is in the corner on a wide screen.
function clearOfBars(bottom, height, main) {
    const middle = main?.width ? main.left + main.width / 2 : document.documentElement.clientWidth / 2;
    const half = list.offsetWidth ? Math.max(...[...list.children].map(x => x.offsetWidth), 0) / 2 : 0;

    for (const bar of document.querySelectorAll(BARS)) {
        const box = bar.getBoundingClientRect();
        const atTheBottom = box.height > 0 && box.height < height / 3 && box.top < height && box.bottom > height - bottom - GAP - list.offsetHeight;

        if (atTheBottom && box.left < middle + half && box.right > middle - half) {
            bottom = Math.max(bottom, height - box.top + GAP);
        }
    }

    return bottom;
}

// Never over a dialog's own Save and Cancel, which on a phone are at the bottom of the screen too.
function clearOfButtons(dialog, bottom, height) {
    const buttons = [...dialog.querySelectorAll('[slot="action"], [slot="footer"]')]
        .map(x => x.getBoundingClientRect())
        .filter(x => x.height > 0);

    if (buttons.length === 0) {
        return bottom;
    }

    const top = Math.min(...buttons.map(x => x.top));
    const end = Math.max(...buttons.map(x => x.bottom));
    const low = height - bottom;

    return low > top - GAP && low - list.offsetHeight < end + GAP ? height - top + GAP : bottom;
}
