// lySectionList.js
// Closes the list of sections (LySectionList) as one is chosen, without waiting for the server, and
// goes back to the top of the sections when the page was scrolled down inside the one before.
(() => {
    document.addEventListener('click', event => {
        const item = event.target instanceof Element ? event.target.closest('.ly-section-item') : null;
        if (!item) {
            return;
        }

        const sheet = item.closest('.ly-section-sheet');
        if (sheet?.matches(':popover-open')) {
            sheet.hidePopover();
        }

        const sections = item.closest('.ly-sections');
        if (sections) {
            sections.querySelector('.ly-sections-body')?.scrollTo(0, 0);
            if (sections.getBoundingClientRect().top < 0) {
                sections.scrollIntoView({ block: 'start' });
            }
        }
    });
})();
