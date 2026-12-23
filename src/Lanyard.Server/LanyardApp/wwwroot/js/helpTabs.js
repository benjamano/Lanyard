// Help pages open on the tab named in ?topic=. Returns false when that tab isn't on the page (a
// topic the company's features hide), so the page can fall back to the first one; otherwise
// brings the tab into view, because in the preview look the tab strip scrolls sideways.
export function reveal(host, tabId) {
    const tab = host?.querySelector(`fluent-tab[id="${CSS.escape(tabId)}"]`);
    if (!tab) {
        return false;
    }
    tab.scrollIntoView({ block: 'nearest', inline: 'nearest' });
    return true;
}

// The id of the first tab on the page.
export function first(host) {
    return host?.querySelector('fluent-tab')?.id ?? null;
}
