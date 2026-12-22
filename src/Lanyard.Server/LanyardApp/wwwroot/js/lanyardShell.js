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
    const inRichText = target instanceof HTMLElement && target.isContentEditable;
    const isShortcut = (event.ctrlKey || event.metaKey) && !event.altKey && event.key.toLowerCase() === 'k' && !inRichText;
    const isSlash = event.key === '/' && !event.ctrlKey && !event.metaKey && !isTyping(target);

    if (isShortcut || isSlash) {
        event.preventDefault();
        shell.invokeMethodAsync('TogglePalette');
    }
};

// Returns whether this is an Apple device, so the shortcut hint can read "⌘K" rather than "Ctrl K".
export function init(dotnetRef) {
    shell = dotnetRef;
    document.addEventListener('keydown', onKeyDown);
    desktop.addEventListener('change', onWidthChange);
    syncTheme();

    const platform = navigator.userAgentData?.platform ?? navigator.platform ?? '';
    return /mac|iphone|ipad/i.test(platform);
}

export function dispose() {
    document.removeEventListener('keydown', onKeyDown);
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

// A row of Fluent tabs scrolls sideways when it's wider than the page (lanyard-ui.css), so the
// current tab is brought into view whenever it changes or a tab list is added: a page can open on
// a later tab, which would otherwise sit out of sight on a phone.
const revealTab = tab => {
    const list = tab.closest('fluent-tablist');
    if (!list || list.scrollWidth <= list.clientWidth) {
        return;
    }

    const box = list.getBoundingClientRect();
    const own = tab.getBoundingClientRect();
    if (own.left < box.left || own.right > box.right) {
        list.scrollLeft += own.left - box.left - (box.width - own.width) / 2;
    }
};

new MutationObserver(records => {
    const tabs = new Set();
    for (const record of records) {
        if (record.type === 'attributes') {
            if (record.target.localName === 'fluent-tab' && record.target.getAttribute('aria-selected') === 'true') {
                tabs.add(record.target);
            }
            continue;
        }

        for (const node of record.addedNodes) {
            if (node instanceof Element) {
                const found = node.matches('fluent-tab[aria-selected="true"]') ? [node] : node.querySelectorAll('fluent-tab[aria-selected="true"]');
                found.forEach(tab => tabs.add(tab));
            }
        }
    }

    if (tabs.size > 0) {
        requestAnimationFrame(() => tabs.forEach(revealTab));
    }
}).observe(document.body, { subtree: true, childList: true, attributes: true, attributeFilter: ['aria-selected'] });
