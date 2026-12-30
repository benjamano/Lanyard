// saveBarPlace.js
// Says whether a save bar is at the bottom of the screen, as data-savebar="low" on .ly-main, so the
// Undo bar can sit above it (lanyard-ui.css). A bar follows the screen only as far as its own card
// goes, so one can also be half way up the page or scrolled out of sight, and then Undo has its
// usual place.
(() => {
    let waiting = 0;

    const place = () => {
        waiting = 0;
        for (const main of document.querySelectorAll('.ly-main')) {
            // Where the Undo bar would be: the last stretch above the tab bar.
            const area = main.getBoundingClientRect();
            const padding = parseFloat(getComputedStyle(main).paddingBottom) || 0;
            const bottom = area.bottom - padding;
            const top = bottom - 80;

            const low = [...main.querySelectorAll('.ly-savebar.is-sticky')].some(bar => {
                const box = bar.getBoundingClientRect();
                return box.height > 0 && box.bottom > top && box.top < bottom;
            });

            if (low !== (main.dataset.savebar === 'low')) {
                if (low) {
                    main.dataset.savebar = 'low';
                } else {
                    delete main.dataset.savebar;
                }
            }
        }
    };

    const soon = () => { waiting ||= requestAnimationFrame(place); };

    // Capture: it is the content area that scrolls, not the page, and scroll doesn't bubble.
    document.addEventListener('scroll', soon, { capture: true, passive: true });
    window.addEventListener('resize', soon);
    new MutationObserver(soon).observe(document.body, { childList: true, subtree: true, attributes: true, attributeFilter: ['class'] });
    soon();
})();
