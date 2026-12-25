// Scrolls a long editor to one of its sections (LySectionNav). A plain "#id" link would resolve
// against <base href="/"> and leave the page, so the buttons call this instead. Focus moves to the
// section's heading so a screen reader carries on from there.
export function jumpTo(id) {
    const target = document.getElementById(id);
    if (!target) {
        return;
    }

    const reduce = window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    const scroll = () => target.scrollIntoView({ block: 'start', behavior: reduce ? 'auto' : 'smooth' });

    // A list slides to its new height when a row is added or opened, and until then the page is too
    // short to scroll all the way.
    const resizing = document.getAnimations().filter(x =>
        x.effect?.target?.contains(target) && Number.isFinite(x.effect.getComputedTiming().endTime));
    if (resizing.length > 0) {
        Promise.allSettled(resizing.map(x => x.finished)).then(scroll);
    } else {
        scroll();
    }

    const heading = target.querySelector('h2, h3') ?? target;
    if (!heading.hasAttribute('tabindex')) {
        heading.setAttribute('tabindex', '-1');
    }
    heading.focus({ preventScroll: true });
}
