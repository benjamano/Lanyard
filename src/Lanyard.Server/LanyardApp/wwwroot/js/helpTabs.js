// Help pages open on the tab named in ?topic=. Brings it into view, because the classic look's tab
// strip scrolls sideways on a phone. Does nothing when that tab isn't on the page (a topic the
// company's features hide): LySections opens the first one instead.
export function reveal(host, tabId) {
    host?.querySelector(`fluent-tab[id="${CSS.escape(tabId)}"]`)?.scrollIntoView({ block: 'nearest', inline: 'nearest' });
}
