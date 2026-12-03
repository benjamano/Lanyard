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

const onKeyDown = event => {
    if (!shell) {
        return;
    }

    // Ctrl+K / Cmd+K opens search from anywhere except a rich-text editor (where it adds a link);
    // "/" does too when you aren't typing.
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
    syncTheme();

    const platform = navigator.userAgentData?.platform ?? navigator.platform ?? '';
    return /mac|iphone|ipad/i.test(platform);
}

export function dispose() {
    document.removeEventListener('keydown', onKeyDown);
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

// While the phone drawer is open the page behind it mustn't scroll.
export function lockScroll(locked) {
    document.documentElement.style.overflow = locked ? 'hidden' : '';
}
