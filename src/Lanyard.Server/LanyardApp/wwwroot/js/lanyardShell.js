// lanyardShell.js
// Keyboard and focus plumbing for the staff app shell (Components/Layout/Staff/MainLayout.razor),
// imported as a module by the layout. Blazor can't conditionally preventDefault per key, or listen
// on the whole document, so those two jobs live here.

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
// On the way down (capture), so it gets there before the button's own handling.
const isButton = element =>
    element instanceof HTMLElement && element.matches('button, a[href], summary, [role="button"], fluent-button, fluent-anchor-button, fluent-menu-item');

const onHeldKey = event => {
    if (event.repeat && (event.key === 'Enter' || event.key === ' ') && document.querySelector('.ly-undo-btn') && event.composedPath().some(isButton)) {
        event.preventDefault();
        event.stopImmediatePropagation();
    }
};

// Returns whether this is an Apple device, so the shortcut hint can read "⌘K" rather than "Ctrl K".
export function init(dotnetRef) {
    shell = dotnetRef;
    document.addEventListener('keydown', onKeyDown);
    document.addEventListener('keydown', onHeldKey, true);
    desktop.addEventListener('change', onWidthChange);
    syncTheme();

    const platform = navigator.userAgentData?.platform ?? navigator.platform ?? '';
    return /mac|iphone|ipad/i.test(platform);
}

export function dispose() {
    document.removeEventListener('keydown', onKeyDown);
    document.removeEventListener('keydown', onHeldKey, true);
    clearInterval(undoWatch);
    desktop.removeEventListener('change', onWidthChange);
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
