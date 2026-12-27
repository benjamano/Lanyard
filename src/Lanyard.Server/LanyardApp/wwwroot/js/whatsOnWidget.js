// whatsOnWidget.js

// The "What's on today" widget lists everything still running or to come, earliest first. Later in
// the day the parties that started hours ago fill the top, so scroll the list to the current (or
// next) party. Only the list's own scroll position moves, never the page's - a dashboard on a
// kiosk screen must not jump.
//
// The list's height often settles after the first render (fit-to-screen layouts, going full
// screen, a TV finishing its resize), so the scroll is re-applied whenever the list changes size -
// until someone scrolls it themselves, after which it's left where they put it.

// newAnchor: a different party is now the one on now, so scroll to it even if someone had
// scrolled. Otherwise the same party has just moved row (one above it finished): follow it only
// if the list is still where we put it.
export function scrollToRow(list, index, newAnchor) {
    if (!list || index < 0) {
        return;
    }

    const state = list.__whatsOnScroll ??= watch(list);
    state.index = index;

    if (newAnchor) {
        state.userScrolled = false;
    }

    if (!state.userScrolled) {
        apply(list, state);
    }
}

export function dispose(list) {
    list?.__whatsOnScroll?.stop();
}

function apply(list, state) {
    const row = list.querySelectorAll('.ly-widget-row')[state.index];

    if (!row) {
        return;
    }

    const offset = row.getBoundingClientRect().top - list.getBoundingClientRect().top;
    list.scrollTo({ top: list.scrollTop + offset, behavior: 'instant' });
}

function watch(list) {
    const state = { index: 0, userScrolled: false };
    const userScrolled = () => { state.userScrolled = true; };
    const events = ['wheel', 'touchstart', 'pointerdown', 'keydown'];

    events.forEach(name => list.addEventListener(name, userScrolled, { passive: true }));

    const observer = new ResizeObserver(() => {
        if (!state.userScrolled) {
            apply(list, state);
        }
    });

    observer.observe(list);

    state.stop = () => {
        observer.disconnect();
        events.forEach(name => list.removeEventListener(name, userScrolled));
        delete list.__whatsOnScroll;
    };

    return state;
}
