// tabReveal.js
// A row of Fluent tabs scrolls sideways when it's wider than the page (lanyard-ui.css, so the new
// look only). The selected tab is brought into view when the page arrives, whenever the selected
// tab changes, and when the page gets narrower: a page can open on a later tab (My shifts on
// Availability), which would otherwise sit out of sight on a phone.
//
// A plain script that runs with the page, and not part of lanyardShell.js. The layout imports
// that module once the page is live, which is after the page has been shown: on a reload the row
// was drawn from its start and moved a moment later. From here the row is in place before the
// page is uncovered (bootCloak.js), and when Blazor redraws it.
(() => {
    const selected = 'fluent-tab[aria-selected="true"]';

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

    const revealSelectedTabs = () => document.querySelectorAll(selected).forEach(revealTab);

    // In the frame the change is drawn in, so the row is never seen anywhere else.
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
                    const found = node.matches(selected) ? [node] : node.querySelectorAll(selected);
                    found.forEach(tab => tabs.add(tab));
                }
            }
        }

        if (tabs.size > 0) {
            requestAnimationFrame(() => tabs.forEach(revealTab));
        }
    }).observe(document.body, { subtree: true, childList: true, attributes: true, attributeFilter: ['aria-selected'] });

    // Tabs that already say which one is selected make no change for the observer to see.
    requestAnimationFrame(revealSelectedTabs);

    // The page's own typeface arrives after the first tabs are measured, and makes them a little
    // wider or narrower. A tab that is still in view is left where it is.
    document.fonts?.ready.then(() => requestAnimationFrame(revealSelectedTabs));

    // A row that fitted can stop fitting when the page gets narrower (a phone turned upright), which
    // changes nothing the observer watches either. Width only: a phone browser's address bar sliding
    // away changes the height on every scroll, and must not pull back a row someone has scrolled.
    let widthSeen = window.innerWidth;
    window.addEventListener('resize', () => {
        if (window.innerWidth !== widthSeen) {
            widthSeen = window.innerWidth;
            requestAnimationFrame(revealSelectedTabs);
        }
    });
})();
