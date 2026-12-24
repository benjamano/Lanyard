// lySectionList.js
// Closes the list of sections (LySectionList) as one is chosen, without waiting for the server, or
// when the dimmed page beside it is tapped, and goes back to the top of the sections when the page
// was scrolled down inside the one before. The sheets of a page's toolbar (LyPageBar) close the same
// way, and its menu is put under its button on a wide screen.
(() => {
    // Asked of the element first: a browser without popovers doesn't know the selector and throws.
    const close = pop => {
        if (pop?.hidePopover && pop.matches(':popover-open')) {
            pop.hidePopover();
        }
    };

    document.addEventListener('click', event => {
        if (!(event.target instanceof Element)) {
            return;
        }

        if (event.target.matches('.ly-section-pop, .ly-bar-pop')) {
            close(event.target);
            return;
        }

        close(event.target.closest('[data-bar-close]')?.closest('.ly-bar-pop'));

        const item = event.target.closest('.ly-section-item');
        if (!item) {
            return;
        }

        close(item.closest('.ly-section-pop'));

        const sections = item.closest('.ly-sections');
        if (sections) {
            sections.querySelector('.ly-sections-body')?.scrollTo(0, 0);

            // The page scrolls inside .ly-content, which starts under the top bar.
            const top = sections.closest('.ly-content')?.getBoundingClientRect().top ?? 0;
            if (sections.getBoundingClientRect().top < top) {
                sections.scrollIntoView({ block: 'start' });
            }
        }
    });

    // Not a bubbling event. The menu hangs from the button's lower right corner.
    document.addEventListener('beforetoggle', event => {
        const pop = event.target;

        if (event.newState !== 'open' || !(pop instanceof Element) || !pop.matches('.ly-bar-menu')) {
            return;
        }

        const button = document.querySelector(`[popovertarget="${pop.id}"]`)?.getBoundingClientRect();

        if (button) {
            pop.style.setProperty('--ly-bar-menu-top', `${button.bottom + 6}px`);
            pop.style.setProperty('--ly-bar-menu-right', `${document.documentElement.clientWidth - button.right}px`);
        }
    }, true);

    // From here the list is part of the page (lanyard-ui.css): a tablet turned on its side.
    window.matchMedia('(min-width: 1100px)').addEventListener('change', () =>
        document.querySelectorAll('.ly-section-pop, .ly-bar-pop').forEach(close));
})();
