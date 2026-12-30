// partyDayWidget.js

// Nobody can scroll a kiosk's screen, so the Party day widget says how many parties are out of
// sight below the list. Only the browser knows how many rows fit.
export function countHidden(list, more) {
    if (!list || !more) {
        return;
    }

    if (!list.__partyDayObserver) {
        const again = () => update(list, more);
        list.__partyDayObserver = new ResizeObserver(again);
        list.__partyDayObserver.observe(list);
        list.addEventListener('scroll', again, { passive: true });
    }

    update(list, more);
}

function update(list, more) {
    // The line takes room of its own, so measure without it first.
    more.hidden = true;

    if (hiddenRows(list) === 0) {
        return;
    }

    more.hidden = false;
    more.textContent = `and ${Math.max(1, hiddenRows(list))} more`;
}

function hiddenRows(list) {
    const bottom = list.getBoundingClientRect().bottom + 1;

    return [...list.children].filter(row => row.getBoundingClientRect().bottom > bottom).length;
}
