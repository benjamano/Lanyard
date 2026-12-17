// Scrolls a long editor to one of its sections (LySectionNav). A plain "#id" link would resolve
// against <base href="/"> and leave the page, so the buttons call this instead. Focus moves to the
// section's heading so a screen reader carries on from there.
export function jumpTo(id) {
    const target = document.getElementById(id);
    if (!target) {
        return;
    }

    const reduce = window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    target.scrollIntoView({ block: 'start', behavior: reduce ? 'auto' : 'smooth' });

    const heading = target.querySelector('h2, h3') ?? target;
    if (!heading.hasAttribute('tabindex')) {
        heading.setAttribute('tabindex', '-1');
    }
    heading.focus({ preventScroll: true });
}

// The skip link: moves keyboard focus to the page's main area (tabindex -1), so the next Tab
// lands on the page's own first control instead of the menu.
export function focusMain() {
    const main = document.getElementById('main-content');
    if (main) {
        main.focus();
    }
}
