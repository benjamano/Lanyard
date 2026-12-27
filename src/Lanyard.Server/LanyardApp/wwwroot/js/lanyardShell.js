// lanyardShell.js
// Keyboard, focus and motion plumbing for the staff app shell (Components/Layout/Staff/MainLayout.razor),
// imported as a module by the layout. Blazor can't conditionally preventDefault per key, listen on
// the whole document, or see where a row was before it moved it, so those jobs live here.

let shell = null;

// Fluent's inputs keep the real <input> in shadow DOM, so at the document the event's target is
// the fluent-* host. composedPath()[0] is the element that actually has focus.
const typingTarget = event => event.composedPath?.()[0] ?? event.target;

const isTyping = target =>
    target instanceof HTMLElement &&
    (target.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(target.tagName) || /^FLUENT-/.test(target.tagName));

// Narrower than isTyping: only where Ctrl+Z already means "undo what I typed". A button or a
// dropdown having focus doesn't count.
const isEditingText = target =>
    target instanceof HTMLElement &&
    (target.isContentEditable ||
        target.tagName === 'TEXTAREA' ||
        (target.tagName === 'INPUT' && !/^(button|checkbox|radio|range|submit|reset|file|color|image)$/i.test(target.type)));

const drawerOpen = () => document.querySelector('.ly-shell')?.dataset.drawer === 'open';

// The drawer only exists below desktop width; widening the window past it closes it, or the page
// behind would stay inert.
const desktop = window.matchMedia('(min-width: 1200px)');
const onWidthChange = () => {
    if (desktop.matches && drawerOpen()) {
        shell?.invokeMethodAsync('CloseDrawer');
    }
};

const onKeyDown = event => {
    if (!shell) {
        return;
    }

    if (event.key === 'Escape' && drawerOpen()) {
        shell.invokeMethodAsync('CloseDrawer');
        return;
    }

    // Ctrl+K / Cmd+K opens search from anywhere except a rich-text editor (where it adds a link);
    // "/" does too when you aren't typing.
    // Not while a dialog is open: search would open behind it.
    if (event.composedPath().some(element => /^(FLUENT-)?DIALOG$/.test(element.tagName ?? ''))) {
        return;
    }

    const target = typingTarget(event);

    // Ctrl+Z / Cmd+Z presses Undo on the toast (LyUndoToast) while it's offered.
    if ((event.ctrlKey || event.metaKey) && !event.shiftKey && !event.altKey && event.key.toLowerCase() === 'z' && !isEditingText(target)) {
        const undo = document.querySelector('.ly-undo-btn');

        if (undo) {
            event.preventDefault();
            undo.click();
            return;
        }
    }

    const inRichText = target instanceof HTMLElement && target.isContentEditable;
    const isShortcut = (event.ctrlKey || event.metaKey) && !event.altKey && event.key.toLowerCase() === 'k' && !inRichText;
    const isSlash = event.key === '/' && !event.ctrlKey && !event.metaKey && !isTyping(target);

    if (isShortcut || isSlash) {
        event.preventDefault();
        shell.invokeMethodAsync('TogglePalette');
    }
};

// A key held down repeats, and on a button every repeat is another press. With Undo on offer the
// list has just moved up under the keyboard's place, so a held Enter would remove row after row,
// each one settling the row before it. While the toast is up, a held key presses a button once.
// The same goes, toast or not, for a button in a list that moves (data-ly-flow, below): the row
// under the keyboard changes with each press, and the keyboard is handed on to the next row or
// back to the one that moved, so a held key would work its way down the list.
// On the way down (capture), so it gets there before the button's own handling.
const isButton = element =>
    element instanceof HTMLElement && element.matches('button, a[href], summary, [role="button"], fluent-button, fluent-anchor-button, fluent-menu-item');

const isFlow = element => element instanceof Element && element.hasAttribute('data-ly-flow');

const onHeldKey = event => {
    if (!event.repeat || (event.key !== 'Enter' && event.key !== ' ')) {
        return;
    }

    const path = event.composedPath();

    if (path.some(isButton) && (document.querySelector('.ly-undo-btn') || path.some(isFlow))) {
        event.preventDefault();
        event.stopImmediatePropagation();
    }
};

// ---- Motion ----------------------------------------------------------------------------------
// Blazor changes the page in one step: a row is there, then it isn't. Two attributes ask for the
// step to be shown instead.
//
//   data-ly-flow  on a list. When a row leaves, arrives or changes place, the rows that are still
//                 there slide to where they now belong, a new row fades in, and the list's height
//                 follows, so whatever is under the list moves with it. The rows need @key:
//                 without one Blazor reuses the first rows for the contents of the next ones, and
//                 as far as the page can tell nothing has moved.
//   data-ly-roll  on a number (LyRoll renders it). A new value rolls in from below when it went
//                 up and from above when it went down, with the old one rolling out ahead of it.
//
// Positions are only read here, and the movement is a Web Animation, which leaves nothing behind
// once it has played. So the page Blazor thinks it has is still the page there is.

const FlowMs = 220;
const FlowEase = 'cubic-bezier(0.2, 0, 0, 1)';     // --ly-ease
const RollMs = 280;
const RollEase = 'cubic-bezier(0.16, 1, 0.3, 1)';  // --ly-ease-out

const calm = window.matchMedia('(prefers-reduced-motion: reduce)');
const moving = () => !calm.matches && !document.hidden;

const flows = new Map();        // list -> { places: row -> { x, y }, height }
const resizing = new WeakMap(); // list -> its height animation, while that runs
const rolls = new WeakMap();    // number -> the text it last showed
let motion = null;              // { changes, sizes } while the shell is up
let settled = false;            // the first page is drawn: a count that turns up after this is news

// Where a row sits in its list. offsetTop and offsetLeft take no notice of transforms or of how
// far the page is scrolled, so a row that is still sliding reports where it is going.
function placeOf(list, row) {
    const parent = row.offsetParent;

    if (parent === list) {
        return { x: row.offsetLeft, y: row.offsetTop };
    }

    // Hidden rows have no parent to measure from; neither do rows in a hidden list.
    return parent && parent === list.offsetParent
        ? { x: row.offsetLeft - list.offsetLeft, y: row.offsetTop - list.offsetTop }
        : null;
}

function measure(list) {
    const places = new Map();

    for (const row of list.children) {
        const place = placeOf(list, row);

        if (place) {
            places.set(row, place);
        }
    }

    return { places, height: getComputedStyle(list).height };
}

function flow(list) {
    const before = flows.get(list);
    const running = resizing.get(list);

    // Part-way through the last change, the height on screen is where this one starts from.
    const fromHeight = running ? getComputedStyle(list).height : before.height;
    running?.cancel();
    resizing.delete(list);

    const after = measure(list);
    flows.set(list, after);
    welcomeBack([...after.places.keys()].filter(row => !before.places.has(row)));

    // Nothing that was here is still here: this is a different list, not a change to the old one.
    if (!moving() || ![...after.places.keys()].some(row => before.places.has(row))) {
        return;
    }

    const top = list.getBoundingClientRect().top;
    const onScreen = y => top + y > -window.innerHeight && top + y < window.innerHeight * 2;

    for (const [row, to] of after.places) {
        const from = before.places.get(row);

        if (!from) {
            // New. It waits for the rows that were in its place to start getting out of the way.
            row.animate([{ opacity: 0 }, { opacity: 0, offset: 0.3 }, { opacity: 1 }], { duration: FlowMs });
            continue;
        }

        const dx = from.x - to.x;
        const dy = from.y - to.y;

        // Added on top of whatever is still playing, so a second change mid-slide carries on from
        // where the row is on screen rather than from where it was heading.
        if ((dx || dy) && (onScreen(from.y) || onScreen(to.y))) {
            row.animate(
                [{ transform: `translate(${dx}px, ${dy}px)` }, { transform: 'none' }],
                { duration: FlowMs, easing: FlowEase, composite: 'add' });
        }
    }

    // The list closes up (or opens) in step with its rows, and takes what's below it along. It is
    // clipped along its bottom edge while it does: a new last row would otherwise be drawn below
    // it. The other three sides are left room, for a focus ring that sits just outside a row.
    if (fromHeight !== after.height && fromHeight.endsWith('px') && after.height.endsWith('px')) {
        const clipPath = 'inset(-6px -6px 0 -6px)';
        const resize = list.animate(
            [{ height: fromHeight, clipPath }, { height: after.height, clipPath }],
            { duration: FlowMs, easing: FlowEase });

        resizing.set(list, resize);
        resize.onfinish = () => {
            if (resizing.get(list) === resize) {
                resizing.delete(list);
            }
        };
    }
}

// Where the keyboard was, so a row that leaves can pass it on.
let lastFocus = null;
let lastAction = null;    // what that control does, when it is in a list that moves
let focusLostAt = 0;      // when it left that for nowhere; 0 if it hasn't, or didn't say (taking the focused element away doesn't always)
let switchedOff = false;  // ...because the page switched the control off while it worked
let putDown = false;      // ...because someone clicked or tapped somewhere else
let pressing = false;     // a click or a tap is being dealt with this very moment
let removedAction = null; // what the button did that the keyboard was on when its row left
let undoneAt = 0;         // when Undo was pressed with the keyboard on it; 0 once that is dealt with
let lastPage = null;      // the page the keyboard was on, by its address
let cameFrom = null;      // while the keyboard is in a window: { control, action, window, page } it went in from

const off = ':disabled, [disabled], [aria-disabled="true"]';
const controls = 'a[href], button, input, select, textarea, summary, fluent-button, fluent-anchor-button, fluent-menu-button';

// What opens over the page and takes the keyboard: a dialog, and search.
const windows = 'dialog, fluent-dialog, [role="dialog"], [role="alertdialog"]';

// Whether a window is open that keeps the keyboard from everything under it. A Fluent dialog's
// own is inside it, out of sight of the page.
const underWindow = () => [...document.querySelectorAll('dialog, fluent-dialog')]
    .some(one => (one.shadowRoot?.querySelector('dialog') ?? one).matches(':modal'));

// What a control does, as far as the page shows it: its words and its icon. Not its name for a
// screen reader, which usually has the row's own name in it ("Remove Tom").
const actionOf = control => `${control.localName}|${control.textContent.trim()}|${control.querySelector('svg')?.innerHTML ?? ''}`;

// Read while the control is at rest: by the time its row leaves it may be showing a spinner.
const onFocusIn = event => {
    const target = event.target instanceof Element ? event.target : null;
    const inside = target?.closest(windows) ?? null;

    if (!inside) {
        cameFrom = null;
    } else if (lastFocus && event.relatedTarget === lastFocus && !lastFocus.closest(windows)) {
        // Straight from a control on the page: where the keyboard goes back to (backFromWindow).
        cameFrom = { control: lastFocus, action: lastAction, window: inside, page: location.pathname };
    }

    lastFocus = target;
    lastAction = lastFocus?.matches(controls) && lastFocus.closest('[data-ly-flow]') ? actionOf(lastFocus) : null;
    lastPage = location.pathname;
    focusLostAt = 0;
    switchedOff = false;
    putDown = false;
    undoneAt = 0;
};

const onFocusOut = event => {
    if (!event.relatedTarget) {
        focusLostAt = performance.now();
        switchedOff = event.target instanceof Element && event.target.matches(off);
        putDown = !switchedOff && pressing;
    }
};

// A press moves the keyboard's place there and then, before the page hears of the click. So
// focus that goes nowhere while the press is still being dealt with was put down on purpose;
// focus that goes when a row leaves, a moment after the click that removed it, was not.
// (mousedown as well as pointerdown: after a tap it is the one that comes just before.)
const onPress = () => {
    pressing = true;
    setTimeout(() => { pressing = false; }, 0);
};

// Undo takes its button off the toast as it is pressed, and the keyboard's place goes with it.
// (Ctrl+Z presses it from wherever the keyboard is, which then stays where it was.)
const onUndo = event => {
    const button = event.target instanceof Element ? event.target.closest('.ly-undo-btn') : null;

    if (button && button === document.activeElement) {
        undoneAt = performance.now();
    }
};

// The row Undo brought back is where the keyboard was before the row left, so it goes back
// there: to the button that removed it when the row has one, or to the first thing in it. Only
// for a single row, soon after Undo, and only if the keyboard is still on nothing.
function welcomeBack(rows) {
    if (rows.length !== 1 || !undoneAt || performance.now() - undoneAt > 5000
        || (document.activeElement && document.activeElement !== document.body)) {
        return;
    }

    undoneAt = 0;

    const [row] = rows;
    const theirs = [...row.querySelectorAll(controls)].filter(control => !control.matches(off));
    const target = theirs.find(control => actionOf(control) === removedAction) ?? (row.matches(controls) ? row : theirs[0]);

    target?.focus({ preventScroll: true });
}

// Whether the keyboard's place is the page's to give back. It is when it went missing in the
// same breath as the list changed, and when the page switched its button off while it worked (a
// button that says "busy" drops the keyboard) and that was a moment ago, not this morning.
// Focus that was put down on purpose, by a click on nothing in particular, stays down.
const mislaid = () =>
    lastFocus !== null
    && !putDown
    && (!document.activeElement || document.activeElement === document.body)
    && (!focusLostAt || performance.now() - focusLostAt < (switchedOff ? 5000 : 250));

// A row that leaves takes the keyboard's place with it, and one that changes place drops it.
// Someone working down a list with the keyboard expects to stay in it: on the same button of the
// row that moved up into the gap, or still on the row they are moving.
function handOver(list, left) {
    // Kept whether or not the keyboard is passed on, for Undo to find its way back by.
    if (lastFocus && !lastFocus.isConnected && left.some(change => change.row.contains(lastFocus))) {
        removedAction = lastAction;
    }

    // The keyboard is in a window that a button in one of these rows opened (the row's request
    // was approved in the window that asks to confirm). The way back from the window is now to
    // whoever has the row's place.
    if (cameFrom?.control && !cameFrom.control.isConnected) {
        const from = left.find(change => change.row.contains(cameFrom.control));

        if (from) {
            cameFrom.control = heir(list, from, cameFrom.control, cameFrom.action);
        }
    }

    if (!mislaid()) {
        return;
    }

    if (lastFocus.isConnected) {
        // Still switched off? giveBack gets it when the page switches it back on.
        if (list.contains(lastFocus) && !lastFocus.matches(off)) {
            lastFocus.focus({ preventScroll: true });
        }

        return;
    }

    const gone = left.find(change => !change.row.isConnected && change.row.contains(lastFocus));

    if (!gone) {
        return;
    }

    const target = heir(list, gone, lastFocus, lastAction);

    if (target && !target.matches(off)) {
        target.focus({ preventScroll: true });
    }
}

// Who gets the keyboard's place when a row leaves with it: null when nobody does.
function heir(list, gone, control, action) {
    // The row that moved up into the gap, or the one before it when the last row left. Blazor
    // leaves comments and text between rows, so the nearest sibling isn't always a row.
    const rowFrom = (node, step) => {
        while (node && !(node instanceof Element && node.parentNode === list)) {
            node = node[step];
        }

        return node;
    };

    const neighbour = rowFrom(gone.next, 'nextSibling') ?? rowFrom(gone.previous, 'previousSibling');

    if (!neighbour) {
        return null;
    }

    // The button that does the same thing in that row. Rows don't all have the same buttons (a
    // task that takes a reading has one more than the task after it), so it is found by what it
    // shows and not by counting: the keyboard must not land on Edit where Remove was. Failing
    // that, a row with one thing to press (a list of links) passes on to the next row's one
    // thing, and a row that is itself the link passes on to the row.
    const theirs = [...neighbour.querySelectorAll(controls)];

    return gone.row === control
        ? neighbour
        : theirs.find(other => actionOf(other) === action)
            ?? (theirs.length === 1 && gone.row.querySelectorAll(controls).length === 1 ? theirs[0] : null);
}

// A window that closes hands the keyboard back to the button that opened it. Fluent does that
// for its dialogs a moment after they close, but not when the dialog's own button was switched
// off while it saved: the keyboard was on nothing by then, and stayed there. And by the time it
// tries, a row whose request was just approved has left the page.
function backFromWindow() {
    if (!cameFrom || cameFrom.window.isConnected || (document.activeElement && document.activeElement !== document.body)) {
        return;
    }

    // Another window is still open over the page (the first one opened it, and went), and
    // nothing under it can take the keyboard. This is tried again when that one has gone too.
    if (underWindow()) {
        return;
    }

    const { control, action, page } = cameFrom;
    cameFrom = null;

    if (control?.isConnected) {
        if (!control.matches(off)) {
            control.focus({ preventScroll: true });
        }

        return;
    }

    // Its row left while the window was still up, and nobody has the row's place: the last
    // request, say. The keyboard carries on from the page, as it does when the window closes
    // first and the row leaves after (fallBack).
    if (action !== null && page === location.pathname) {
        document.getElementById('main-content')?.focus({ preventScroll: true });
    }
}

// The row the keyboard was on has left, and nobody took its place: it was the last one (its list
// may have gone with it), or the row after it has no such button. The keyboard carries on from
// the page, not from nowhere, where the next Tab would start again at the top. Not after a move
// to another page, which takes everything with it.
function fallBack() {
    if (lastAction !== null && !lastFocus.isConnected && lastPage === location.pathname && mislaid()) {
        document.getElementById('main-content')?.focus({ preventScroll: true });
    }
}

// The button the keyboard was on has been switched back on. In a list that moves, the page was
// only busy with that row (saving its new place, say), so the keyboard goes back to it. Only to
// that button: when it stays off (the first row can't move up any further) the keyboard is not
// passed to the one beside it, which does something else.
function giveBack() {
    if (switchedOff && mislaid() && lastFocus.isConnected && !lastFocus.matches(off) && lastFocus.closest('[data-ly-flow]')) {
        lastFocus.focus({ preventScroll: true });
    }
}

function roll(number) {
    const now = number.textContent.trim();
    const was = rolls.get(number);
    const wheel = number.firstElementChild;
    rolls.set(number, now);

    // offsetParent: not for a number nobody can see, such as the menu's while it is closed.
    if (was === now || !wheel || !moving() || !number.offsetParent) {
        return;
    }

    const down = parseFloat(now) < parseFloat(was);

    // The old value sits one step above the new one (below, when the number went down), and the
    // two travel together like a counter's wheel. LyRoll's window hides whichever is outside it.
    wheel.getAnimations().forEach(animation => animation.cancel());
    wheel.dataset.lyWas = was;
    wheel.dataset.lyDir = down ? 'down' : 'up';

    const step = 'calc(100% + 0.3em)';
    const turn = wheel.animate(
        [{ transform: `translateY(${down ? `calc(-1 * ${step})` : step})` }, { transform: 'none' }],
        { duration: RollMs, easing: RollEase });

    const done = () => {
        if (wheel.dataset.lyWas === was) {
            delete wheel.dataset.lyWas;
            delete wheel.dataset.lyDir;
        }
    };

    turn.onfinish = done;
    turn.oncancel = done;
}

// Lists and numbers that have just arrived on the page, and lists that have left it.
function adopt() {
    for (const element of document.querySelectorAll('[data-ly-flow], [data-ly-roll]')) {
        if (element.hasAttribute('data-ly-flow')) {
            if (!flows.has(element)) {
                const first = measure(element);
                flows.set(element, first);
                motion.sizes.observe(element);

                // The list's only row left, the list went with it, and Undo has brought both back.
                welcomeBack([...first.places.keys()]);
            }
        } else if (!rolls.has(element)) {
            rolls.set(element, element.textContent.trim());

            // A count that wasn't there a moment ago (the first unread message): its pill arrives.
            if (settled && element.dataset.lyRoll === 'pop' && element.offsetParent && moving()) {
                (element.closest('.ly-count') ?? element).animate(
                    [{ transform: 'scale(0.5)', opacity: 0 }, { transform: 'none', opacity: 1 }],
                    { duration: RollMs, easing: RollEase });
            }
        }
    }

    for (const list of flows.keys()) {
        if (!list.isConnected) {
            flows.delete(list);
            motion.sizes.unobserve(list);
        }
    }
}

function onChanges(records) {
    const lists = new Map();  // list -> the rows that left it
    const numbers = new Set();
    let arrived = false;
    let switchedOn = false;

    for (const record of records) {
        if (record.type === 'attributes') {
            switchedOn ||= record.target === lastFocus;
            continue;
        }

        if (record.type === 'characterData') {
            const number = record.target.parentElement?.closest('[data-ly-roll]');

            if (number && rolls.has(number)) {
                numbers.add(number);
            }

            continue;
        }

        arrived ||= record.addedNodes.length > 0;

        if (flows.has(record.target)) {
            const left = lists.get(record.target) ?? [];

            for (const row of record.removedNodes) {
                left.push({ row, next: record.nextSibling, previous: record.previousSibling });
            }

            lists.set(record.target, left);
        } else if (rolls.has(record.target)) {
            numbers.add(record.target);
        } else if (record.target.parentElement && rolls.has(record.target.parentElement)) {
            // LyRoll is number > wheel > text, and Blazor sometimes swaps the text node itself.
            numbers.add(record.target.parentElement);
        }
    }

    for (const [list, left] of lists) {
        if (list.isConnected) {
            handOver(list, left);
            flow(list);
        }
    }

    backFromWindow();
    fallBack();

    if (switchedOn) {
        giveBack();
    }

    numbers.forEach(roll);

    if (arrived || lists.size > 0) {
        adopt();
    }

    // A page that has come or gone took its title with it.
    if (arrived || (titled && !titled.title.isConnected)) {
        watchTitle();
    }
}

// A list that changes size without gaining or losing a row (the window, a row that grows) has
// its rows in new places. Not while its own height is being animated: that isn't its real size.
function onResize(entries) {
    for (const { target } of entries) {
        if (flows.has(target) && !resizing.has(target)) {
            flows.set(target, measure(target));
        }
    }
}

function startMotion() {
    motion = { changes: new MutationObserver(onChanges), sizes: new ResizeObserver(onResize) };
    motion.changes.observe(document.body, { childList: true, characterData: true, subtree: true, attributes: true, attributeFilter: ['disabled', 'aria-disabled'] });
    document.addEventListener('focusin', onFocusIn);
    document.addEventListener('focusout', onFocusOut);
    document.addEventListener('pointerdown', onPress, true);
    document.addEventListener('mousedown', onPress, true);
    document.addEventListener('click', onUndo, true);
    adopt();
    setTimeout(() => { settled = true; }, 1500);
}

function stopMotion() {
    motion?.changes.disconnect();
    motion?.sizes.disconnect();
    motion = null;
    flows.clear();
    settled = false;
    lastFocus = null;
    lastAction = null;
    lastPage = null;
    cameFrom = null;
    removedAction = null;
    undoneAt = 0;
    document.removeEventListener('focusin', onFocusIn);
    document.removeEventListener('focusout', onFocusOut);
    document.removeEventListener('pointerdown', onPress, true);
    document.removeEventListener('mousedown', onPress, true);
    document.removeEventListener('click', onUndo, true);
}

// ---- App touches ------------------------------------------------------------------------------
// What the iPhone and Android apps (src/Lanyard.Mobile) can do that a page can't: a tick under the
// finger, a number on the app's icon, and shortcuts when the icon is held down. The page asks
// Capacitor's plugins for each, and every one of them is extra: in a browser, or in an app that
// was installed before these plugins went in, there is nothing to ask and nothing happens.
//
//   A tick      when a pull or a swipe reaches the point where letting go will act, and a firmer
//               one when something has been done and Undo is on offer.
//   The count   the menu's counts added up (AppTouches.BadgeCount). An installed web app gets it
//               too, where the browser can badge an icon. It is as fresh as the last time the app
//               was open.
//   Shortcuts   the phone's tabs (AppTouches.Shortcuts). lanyardMobile.js opens the one tapped,
//               because that can happen on any page, signed in or not.

let lastBadge = null;       // what the icon was last told, so it is only told when that changes
let lastShortcuts = null;
let badgeWanted = 0;        // what it is about to be told
let badgeTimer = 0;         // ...once the count has stopped changing; 0 when nothing is waiting
let badgeSending = Promise.resolve();

function plugin(name) {
    try {
        return window.Capacitor?.Plugins?.[name] ?? null;
    } catch {
        return null;
    }
}

function inApp() {
    try {
        return !!window.Capacitor?.isNativePlatform?.();
    } catch {
        return false;
    }
}

// kind: 'tick' (you have reached the mark) or 'done' (it happened).
function buzz(kind) {
    const haptics = plugin('Haptics');

    if (!haptics) {
        return;
    }

    try {
        const asked = kind === 'done' ? haptics.notification?.({ type: 'SUCCESS' }) : haptics.impact?.({ style: 'LIGHT' });
        asked?.catch?.(() => { });
    } catch {
        // No tick this time.
    }
}

// The menu's counts arrive one after another as a page starts (unread chat, then the requests
// waiting), so the icon is told once they have stopped changing for a moment.
export function setAppBadge(count) {
    badgeWanted = Number.isFinite(count) && count > 0 ? Math.floor(count) : 0;
    clearTimeout(badgeTimer);
    badgeTimer = setTimeout(queueAppBadge, 600);
}

// One at a time, so a slow answer about an old count can't land after a newer one.
function queueAppBadge() {
    clearTimeout(badgeTimer);
    badgeTimer = 0;
    badgeSending = badgeSending.then(sendAppBadge, sendAppBadge);
}

// A phone stops a page's timers the moment the app is put away, which is exactly when the icon
// is next looked at: a count still waiting to settle goes now.
const onPutAway = () => {
    if (document.visibilityState === 'hidden' && badgeTimer) {
        queueAppBadge();
    }
};

async function sendAppBadge() {
    const count = badgeWanted;

    if (count === lastBadge) {
        return;
    }

    try {
        const badge = plugin('Badge');

        if (badge) {
            if (count === 0) {
                await badge.clear();
            } else {
                // An iPhone only shows a number once notifications are allowed, and the plugin
                // would ask for that itself on the spot. Asking belongs to the Notifications card,
                // inside a tap, so until someone has said yes there the icon stays bare.
                const allowed = await badge.checkPermissions();

                if (allowed?.display !== 'granted') {
                    return;
                }

                await badge.set({ count });
            }
        } else if (inApp()) {
            return;
        } else if (count > 0) {
            await navigator.setAppBadge?.(count);
        } else {
            await navigator.clearAppBadge?.();
        }

        lastBadge = count;
    } catch {
        // The icon keeps what it had.
    }
}

// shortcuts: [{ id, title, iosIcon, androidIcon }], the id being the page's address.
export async function setAppShortcuts(shortcuts) {
    const appShortcuts = plugin('AppShortcuts');
    const wanted = Array.isArray(shortcuts) ? shortcuts.filter(x => x?.id && x.title) : [];
    const key = JSON.stringify(wanted);

    if (!appShortcuts || key === lastShortcuts) {
        return;
    }

    try {
        if (wanted.length === 0) {
            await appShortcuts.clear();
        } else {
            await appShortcuts.set({
                shortcuts: wanted.map(x => ({
                    id: x.id,
                    title: x.title,
                    ...(x.iosIcon ? { iosIcon: x.iosIcon } : {}),
                    ...(x.androidIcon ? { androidIcon: x.androidIcon } : {})
                }))
            });
        }

        lastShortcuts = key;
    } catch {
        // The icon keeps the shortcuts it had.
    }
}

// ---- The phone -------------------------------------------------------------------------------
// What a finger does that a mouse doesn't. None of it is the only way to do anything: the title is
// still on the page, the buttons are still on the row, and a refresh is only a refresh.
//
//   The bar's one line   A page with a title of its own (ly-page-title) has the venue in the bar.
//                        When the title has scrolled off the top it is written into the bar
//                        instead (ly-topbar-title, which nothing else writes to), and a tap on it
//                        goes back to the top.
//   Pull to refresh      Pulling the page down from its top brings the badge down on its cord
//                        (ly-pull). Let go past the mark and the page starts again.
//   Swipe a row          A row with data-ly-swipe-right or data-ly-swipe-left (what the panel
//                        behind it says) follows a sideways finger, and letting go past the mark
//                        presses the button inside it marked data-ly-swipe-go="right" or "left".
//                        The button does whatever it always does, questions included.

const PullBy = 64;    // how far the badge comes down before letting go refreshes
const SwipeBy = 88;   // how far a row travels before letting go presses its button
const Slack = 10;     // a finger moves this far before it has said which way it is going

let titled = null;      // { title, watch }: the page title being watched, if the page has one
let touch = null;       // the one finger that is down, while it might be a pull or a swipe
let refreshing = false;

function watchTitle() {
    const bar = document.querySelector('.ly-topbar');
    const area = document.querySelector('.ly-content');
    const slot = bar?.querySelector('.ly-topbar-title');
    const title = area?.querySelector('.ly-page-title') ?? null;

    if (titled?.title === title) {
        return;
    }

    titled?.watch.disconnect();
    titled = null;

    if (bar) {
        delete bar.dataset.title;
    }

    if (!bar || !slot || !title) {
        return;
    }

    const watch = new IntersectionObserver(([entry]) => {
        // Off the top. A title that is off the bottom hasn't been reached yet, and one with no
        // height isn't drawn at all (it is inside something hidden).
        if (!entry.isIntersecting && entry.boundingClientRect.height > 0 && entry.boundingClientRect.bottom <= (entry.rootBounds?.top ?? 0)) {
            // A LyPageBar's title holds a button and a line for the location, so it says its own name.
            const text = title.dataset.barTitle ?? title.textContent.trim();

            if (slot.textContent !== text) {
                slot.textContent = text;
            }

            bar.dataset.title = 'away';
        } else if (bar.dataset.title === 'away') {
            // "back", not nothing: the venue slides back in, which it doesn't do when a page opens.
            bar.dataset.title = 'back';
        }
    }, { root: area });

    watch.observe(title);
    titled = { title, watch };
}

const onBarTap = event => {
    const where = event.target instanceof Element ? event.target.closest('.ly-topbar[data-title="away"] .ly-crumbs') : null;

    if (where) {
        document.querySelector('.ly-content')?.scrollTo({ top: 0, behavior: moving() ? 'smooth' : 'auto' });
    }
};

// Things that want the drag for themselves.
const takesDrag = 'input, textarea, select, [contenteditable]:not([contenteditable="false"]), fluent-text-input, fluent-textarea, [draggable="true"], canvas, fluent-slider, [data-ly-no-pull]';

// Somewhere to type. A fluent input is focused inside its own shadow tree.
const typedIn = 'input:not([type="checkbox"], [type="radio"], [type="button"], [type="submit"], [type="range"]), textarea, [contenteditable]:not([contenteditable="false"])';

// Whether something between the finger and the page scrolls by itself (Chat's messages, a wide
// table), or takes drags: named above, or says so with touch-action (a fader, the volume, a widget
// being moved in the dashboard designer). Pulling down on those belongs to them.
function hasOwnDrag(from, area) {
    for (let node = from; node && node !== area; node = node.parentElement) {
        if (node.matches(takesDrag)) {
            return true;
        }

        const style = getComputedStyle(node);

        if (!/auto|manipulation|pan-y/.test(style.touchAction)
            || (node.scrollHeight > node.clientHeight + 1 && /auto|scroll/.test(style.overflowY))) {
            return true;
        }
    }

    return false;
}

// Whether they are in the middle of typing something. A pull then is a slip of the thumb, and the
// page starting again would throw the words away.
function typing() {
    let at = document.activeElement;

    while (at?.shadowRoot?.activeElement) {
        at = at.shadowRoot.activeElement;
    }

    return !!at?.matches?.(typedIn);
}

const goButton = (row, side) => row.querySelector(`[data-ly-swipe-go="${side}"]:not(:disabled):not([aria-disabled="true"])`);

const onTouchStart = event => {
    endTouch(false);

    if (event.touches.length !== 1 || !(event.target instanceof Element)) {
        return;
    }

    const { clientX: x, clientY: y } = event.touches[0];
    const area = document.querySelector('.ly-content');
    const cord = document.querySelector('.ly-pull');

    // Not from the screen's edge, which is the phone's own "back".
    const row = x > 24 && x < window.innerWidth - 24 && !event.target.closest(takesDrag)
        ? event.target.closest('[data-ly-swipe-right], [data-ly-swipe-left]')
        : null;

    const pull = !refreshing && cord && cord.offsetParent && area?.contains(event.target) && area.scrollTop <= 0 && !hasOwnDrag(event.target, area) && !typing()
        ? { area, cord }
        : null;

    if (row || pull) {
        touch = { x, y, row, pull, kind: null, by: 0, side: null, ready: false };
        document.addEventListener('touchmove', onTouchMove, { passive: false });
    }
};

const onTouchMove = event => {
    if (!touch) {
        return;
    }

    if (event.touches.length !== 1) {
        endTouch(false);
        return;
    }

    const dx = event.touches[0].clientX - touch.x;
    const dy = event.touches[0].clientY - touch.y;

    if (!touch.kind) {
        if (Math.abs(dx) < Slack && Math.abs(dy) < Slack) {
            return;
        }

        if (touch.row && Math.abs(dx) > Math.abs(dy) * 1.5 && goButton(touch.row, dx > 0 ? 'right' : 'left')) {
            touch.kind = 'swipe';
        } else if (touch.pull && dy > 0 && dy > Math.abs(dx) * 1.5 && touch.pull.area.scrollTop <= 0) {
            touch.kind = 'pull';
        } else {
            // Scrolling, or a row with nothing on that side: the page has it.
            endTouch(false);
            return;
        }
    }

    if (event.cancelable) {
        event.preventDefault();
    }

    if (touch.kind === 'pull') {
        const { cord } = touch.pull;

        // It gives less the further it comes, like something on elastic.
        touch.by = Math.max(0, Math.min(124, (dy - Slack) * 0.55));
        cord.style.setProperty('--ly-pull', `${touch.by}px`);

        const ready = touch.by >= PullBy;

        if (ready && !touch.ready) {
            buzz('tick');
        }

        touch.ready = ready;
        cord.dataset.pull = ready ? 'ready' : 'pulling';
        return;
    }

    const side = dx > 0 ? 'right' : 'left';
    const reach = Math.abs(dx) - Slack;
    const button = goButton(touch.row, side);

    // Past the mark it barely moves, and a side with no button gives a little and stops.
    touch.by = button ? Math.min(reach, SwipeBy) + Math.max(0, reach - SwipeBy) * 0.2 : Math.min(reach * 0.2, 14);
    const ready = !!button && reach >= SwipeBy;

    if (ready && !touch.ready) {
        buzz('tick');
    }

    touch.side = side;
    touch.ready = ready;
    touch.row.style.transform = `translateX(${side === 'right' ? touch.by : -touch.by}px)`;
    touch.row.dataset.lySwiping = button ? (touch.ready ? `${side} ready` : side) : 'none';
};

// The finger has gone. act: it was lifted (and not taken away by a second finger or a phone call).
function endTouch(act) {
    document.removeEventListener('touchmove', onTouchMove);

    const ended = touch;
    touch = null;

    if (!ended?.kind) {
        return;
    }

    if (ended.kind === 'pull') {
        const { cord } = ended.pull;

        if (act && ended.by >= PullBy && shell) {
            // Held where it is, swinging, while the page starts again; then let go.
            refreshing = true;
            cord.dataset.pull = 'refreshing';
            cord.style.setProperty('--ly-pull', `${PullBy - 8}px`);

            const done = () => setTimeout(() => {
                refreshing = false;
                letGo(cord);
            }, 800);

            shell.invokeMethodAsync('Refresh').then(done, done);
        } else {
            letGo(cord);
        }

        return;
    }

    const { row } = ended;
    const from = row.style.transform;
    const settle = () => { delete row.dataset.lySwiping; };

    row.style.transform = '';

    if (from && moving()) {
        const back = row.animate([{ transform: from }, { transform: 'none' }], { duration: 180, easing: FlowEase });
        back.onfinish = settle;
        back.oncancel = settle;
    } else {
        settle();
    }

    if (act && ended.ready) {
        goButton(row, ended.side)?.click();
    }
}

function letGo(cord) {
    delete cord.dataset.pull;
    cord.style.removeProperty('--ly-pull');
}

const onTouchEnd = () => endTouch(true);
const onTouchCancel = () => endTouch(false);

function startPhone() {
    document.addEventListener('touchstart', onTouchStart, { passive: true });
    document.addEventListener('touchend', onTouchEnd);
    document.addEventListener('touchcancel', onTouchCancel);
    document.addEventListener('click', onBarTap);
    watchTitle();
}

function stopPhone() {
    endTouch(false);
    document.removeEventListener('touchstart', onTouchStart);
    document.removeEventListener('touchend', onTouchEnd);
    document.removeEventListener('touchcancel', onTouchCancel);
    document.removeEventListener('click', onBarTap);
    titled?.watch.disconnect();
    titled = null;
    refreshing = false;
}

// The phone bar's tabs (PhoneTabs.cs), kept where the server can read them as it draws the page.
export function saveTabs(value) {
    const secure = location.protocol === 'https:' ? '; secure' : '';

    document.cookie = value
        ? `lanyard.tabs=${encodeURIComponent(value)}; path=/; max-age=31536000; samesite=lax${secure}`
        : `lanyard.tabs=; path=/; max-age=0; samesite=lax${secure}`;
}

// Returns whether this is an Apple device, so the shortcut hint can read "⌘K" rather than "Ctrl K".
export function init(dotnetRef) {
    shell = dotnetRef;
    document.addEventListener('keydown', onKeyDown);
    document.addEventListener('keydown', onHeldKey, true);
    desktop.addEventListener('change', onWidthChange);
    syncTheme();
    startMotion();
    startPhone();
    document.addEventListener('visibilitychange', onPutAway);

    const platform = navigator.userAgentData?.platform ?? navigator.platform ?? '';
    return /mac|iphone|ipad/i.test(platform);
}

export function dispose() {
    document.removeEventListener('keydown', onKeyDown);
    document.removeEventListener('keydown', onHeldKey, true);
    clearInterval(undoWatch);
    clearTimeout(badgeTimer);
    badgeTimer = 0;
    document.removeEventListener('visibilitychange', onPutAway);
    desktop.removeEventListener('change', onWidthChange);
    stopMotion();
    stopPhone();
    shell = null;
}

// The palette's search box: focus it, and stop the arrow/enter keys moving the caret or
// submitting anything - Blazor moves the selection on the same keys.
export function focusPalette(input) {
    if (!input) {
        return;
    }

    if (!input.dataset.lyBound) {
        input.dataset.lyBound = '1';
        input.addEventListener('keydown', event => {
            if (event.key === 'ArrowUp' || event.key === 'ArrowDown' || event.key === 'Enter') {
                event.preventDefault();
            }
        });
    }

    input.focus();
}

export function reveal(id) {
    document.getElementById(id)?.scrollIntoView({ block: 'nearest' });
}

// A row that is deleted takes the button the keyboard was on with it, and pressing Undo takes the
// toast's button. Carry on from the page instead of from nowhere. It waits a moment, because the
// row can leave in the update after the one that brought the toast.
export function restoreFocus() {
    setTimeout(() => {
        if (!document.activeElement || document.activeElement === document.body) {
            document.getElementById('main-content')?.focus({ preventScroll: true });
        }
    }, 80);
}

// The Undo toast's clock waits while nobody can reach its button: a dialog is open over the page,
// or something else is on top of it. Only the browser can tell, so this looks a few times a second
// for as long as Undo is on offer, and tells LyUndoToast when the answer changes.
let undoWatch = 0;

export function watchUndo(toast, id) {
    clearInterval(undoWatch);
    buzz('done');

    let covered = false;

    const watch = setInterval(() => {
        const button = document.querySelector('.ly-undo-btn');

        if (!button) {
            clearInterval(watch);
            return;
        }

        // What a click on the middle of the button would land on. Under a dialog that is the
        // dialog, wherever on the page it is drawn.
        const box = button.getBoundingClientRect();
        const top = document.elementFromPoint(box.left + box.width / 2, box.top + box.height / 2);
        const now = !top?.closest('.ly-undo');

        if (now !== covered) {
            covered = now;
            toast.invokeMethodAsync('SetCovered', id, covered).catch(() => clearInterval(watch));
        }
    }, 250);

    undoWatch = watch;
}

// bootCloak.js marks <html> with the theme before first paint; the theme service only updates
// <body>. Keep the two in step so the page background behind <body> matches after a switch.
export function syncTheme() {
    const dark = document.body.getAttribute('data-theme') === 'dark';
    document.documentElement.setAttribute('data-app-theme', dark ? 'dark' : 'light');
}

// Hides or shows the desktop sidebar. bootCloak.js restores the choice before first paint. Returns
// false below desktop width, where the menu is a drawer instead.
export function toggleSidebar() {
    if (!desktop.matches) {
        return false;
    }

    const root = document.documentElement;
    const hidden = !root.hasAttribute('data-nav-hidden');
    root.toggleAttribute('data-nav-hidden', hidden);
    try { localStorage.setItem('lanyard.navHidden', hidden ? '1' : ''); } catch { }
    return true;
}

// Opening the phone menu puts the keyboard in it and brings the current page's link into view, so a
// link near it doesn't need a long scroll; closing it goes back to the button that opened it.
let openedFrom = null;

export function drawerChanged(open) {
    if (open) {
        openedFrom = document.activeElement;
        // A frame later: a hidden element can't take focus, and the drawer has only just been shown.
        requestAnimationFrame(() => requestAnimationFrame(() => {
            revealActive();
            document.querySelector('.ly-sidebar-close')?.focus({ preventScroll: true });
        }));
    } else {
        openedFrom?.focus?.({ preventScroll: true });
        openedFrom = null;
    }
}

export function revealActive() {
    const nav = document.querySelector('.ly-nav');
    const active = nav?.querySelector('a.active');
    if (!active || active.offsetHeight === 0) {
        return;
    }

    const box = nav.getBoundingClientRect();
    const link = active.getBoundingClientRect();
    if (link.top < box.top || link.bottom > box.bottom - 28) {
        nav.scrollTop += link.top - box.top - (box.height - link.height) / 2;
    }
}

// The content area scrolls rather than the window, so Blazor's own reset on navigation misses it.
export function scrollToTop() {
    document.querySelector('.ly-content')?.scrollTo({ top: 0, behavior: 'instant' });
}
