// courseWalkthrough.js
//
// Positions the spotlight and the callout card for the course player walkthrough
// (CourseWalkthrough.razor). Blazor renders both elements; this only moves them.
//
// The spotlight is a fixed box laid over the highlighted element, and its huge
// box-shadow dims everything else. The card is placed below the element when it
// fits, above it when it doesn't, and inside the element's visible area as a last
// resort (a tall section body on a phone fills the whole screen).
//
// Positions are refreshed every animation frame while the walkthrough is open
// rather than on resize/scroll events: the wizard re-lays itself out when
// viewportWatcher moves the stepper to the top, and content scrolls inside an
// ancestor rather than the window, neither of which fires a window event. Styles
// are only written when a rect actually changes, so an idle frame costs one
// getBoundingClientRect per element.

export const courseWalkthrough = (() => {
    const PADDING_PX = 6;
    const GAP_PX = 12;
    const EDGE_PX = 12;

    let spotlightEl = null;
    let calloutEl = null;
    let targetSelector = null;
    let frameHandle = null;
    let lastKey = null;
    let band = null;
    let bandAge = 0;
    let trapping = false;
    let returnFocusTo = null;

    function findTarget() {
        if (!targetSelector) {
            return null;
        }

        // The first match on screen: a selector can name one thing for a phone and another for a
        // wider screen (the button that opens the section list, and the list).
        return [...document.querySelectorAll(targetSelector)].find(el => {
            const rect = el.getBoundingClientRect();
            return rect.width > 0 && rect.height > 0;
        }) ?? null;
    }

    // The bars fixed to the top and bottom of the screen: the app's top bar, a phone's tab bar and
    // the course's own Previous/Next bar. The spotlight is kept between them, so its outline is
    // never drawn across one - unless what it points at is inside a bar, which is then left alone.
    function fixedAncestor(el) {
        for (let node = el; node && node !== document.body && node !== document.documentElement; node = node.parentElement) {
            const position = getComputedStyle(node).position;

            if (position === 'fixed' || position === 'sticky') {
                return node;
            }
        }

        return null;
    }

    function barAt(x, y, target) {
        for (const el of document.elementsFromPoint(x, y)) {
            if (el === spotlightEl || el === calloutEl || calloutEl.contains(el) || el.classList.contains('cw-blocker')) {
                continue;
            }

            const bar = fixedAncestor(el);
            return bar && !bar.contains(target) ? bar : null;
        }

        return null;
    }

    function visibleBand(target) {
        const x = window.innerWidth / 2;
        const viewportHeight = window.innerHeight;
        let top = 0;
        let bottom = viewportHeight;

        for (let i = 0; i < 4; i++) {
            const bar = barAt(x, top + 1, target);
            const rect = bar?.getBoundingClientRect();

            // Something fixed that fills the screen is a page shell, not a bar.
            if (!rect || rect.height > viewportHeight / 2 || rect.bottom <= top) {
                break;
            }

            top = rect.bottom;
        }

        for (let i = 0; i < 4; i++) {
            const bar = barAt(x, bottom - 1, target);
            const rect = bar?.getBoundingClientRect();

            if (!rect || rect.height > viewportHeight / 2 || rect.top >= bottom) {
                break;
            }

            bottom = rect.top;
        }

        return bottom - top > 80 ? { top, bottom } : { top: 0, bottom: viewportHeight };
    }

    // Hit-testing every frame would be wasteful: the bars are found again a few times a second.
    function currentBand(target) {
        if (!band || bandAge++ > 20) {
            band = visibleBand(target);
            bandAge = 0;
        }

        return band;
    }

    // Tab stays inside the card: it is a modal dialog, and the page behind it is covered.
    function onKeyDown(event) {
        if (event.key !== 'Tab' || !calloutEl) {
            return;
        }

        const items = [...calloutEl.querySelectorAll('fluent-button, button, a[href]')]
            .filter(el => !el.hasAttribute('disabled') && el.getClientRects().length > 0);

        event.preventDefault();

        if (items.length === 0) {
            calloutEl.focus({ preventScroll: true });
            return;
        }

        const active = document.activeElement;
        const at = items.findIndex(el => el === active || el.contains(active));
        const next = at === -1
            ? (event.shiftKey ? items.length - 1 : 0)
            : (at + (event.shiftKey ? -1 : 1) + items.length) % items.length;

        items[next].focus({ preventScroll: true });
    }

    function place() {
        if (!spotlightEl || !calloutEl) {
            return;
        }

        const viewportWidth = window.innerWidth;
        const viewportHeight = window.innerHeight;
        const cardWidth = calloutEl.offsetWidth;
        const cardHeight = calloutEl.offsetHeight;
        const target = findTarget();

        if (!target) {
            const key = `centre|${viewportWidth}|${viewportHeight}|${cardWidth}|${cardHeight}`;

            if (key === lastKey) {
                return;
            }

            lastKey = key;

            // Nothing to point at: dim the whole page. Chromium doesn't paint a box-shadow on a
            // zero-size box, so the spotlight covers the viewport and dims with its background.
            spotlightEl.dataset.mode = 'none';
            Object.assign(spotlightEl.style, {
                top: '0px', left: '0px', width: `${viewportWidth}px`, height: `${viewportHeight}px`
            });
            Object.assign(calloutEl.style, {
                top: `${Math.max(EDGE_PX, (viewportHeight - cardHeight) / 2)}px`,
                left: `${Math.max(EDGE_PX, (viewportWidth - cardWidth) / 2)}px`
            });
            return;
        }

        const rect = target.getBoundingClientRect();

        // Clamp to what can be seen between the fixed bars, so a section body taller than the
        // screen gets a spotlight edge you can actually see.
        const visible = currentBand(target);
        const top = Math.max(rect.top - PADDING_PX, visible.top + EDGE_PX / 2);
        const left = Math.max(rect.left - PADDING_PX, EDGE_PX / 2);
        const bottom = Math.min(rect.bottom + PADDING_PX, visible.bottom - EDGE_PX / 2);
        const right = Math.min(rect.right + PADDING_PX, viewportWidth - EDGE_PX / 2);

        const key = `${top}|${left}|${bottom}|${right}|${viewportWidth}|${viewportHeight}|${cardWidth}|${cardHeight}`;

        if (key === lastKey) {
            return;
        }

        lastKey = key;

        spotlightEl.dataset.mode = 'target';
        Object.assign(spotlightEl.style, {
            top: `${top}px`, left: `${left}px`, width: `${Math.max(0, right - left)}px`, height: `${Math.max(0, bottom - top)}px`
        });

        let cardTop;

        if (bottom + GAP_PX + cardHeight <= viewportHeight - EDGE_PX) {
            cardTop = bottom + GAP_PX;
        } else if (top - GAP_PX - cardHeight >= EDGE_PX) {
            cardTop = top - GAP_PX - cardHeight;
        } else {
            cardTop = Math.max(EDGE_PX, bottom - cardHeight - GAP_PX);
        }

        const centredLeft = left + (right - left) / 2 - cardWidth / 2;
        const cardLeft = Math.min(Math.max(EDGE_PX, centredLeft), viewportWidth - cardWidth - EDGE_PX);

        Object.assign(calloutEl.style, { top: `${cardTop}px`, left: `${Math.max(EDGE_PX, cardLeft)}px` });
    }

    function loop() {
        place();
        frameHandle = window.requestAnimationFrame(loop);
    }

    function show(spotlight, callout, selector) {
        spotlightEl = spotlight;
        calloutEl = callout;
        targetSelector = selector || null;
        lastKey = null;
        band = null;

        if (!trapping) {
            trapping = true;
            returnFocusTo = document.activeElement;
            document.addEventListener('keydown', onKeyDown, true);
        }

        const target = findTarget();

        if (target) {
            target.scrollIntoView({ block: 'nearest', inline: 'nearest' });
        }

        if (frameHandle === null) {
            loop();
        } else {
            place();
        }

        // Move keyboard focus to the card so Esc and Tab work straight away.
        const primary = callout.querySelector('[data-walkthrough-primary]');
        (primary || callout).focus({ preventScroll: true });
    }

    function hide() {
        if (frameHandle !== null) {
            window.cancelAnimationFrame(frameHandle);
            frameHandle = null;
        }

        if (trapping) {
            trapping = false;
            document.removeEventListener('keydown', onKeyDown, true);

            // Back to the button that opened the tour.
            if (returnFocusTo?.isConnected) {
                returnFocusTo.focus({ preventScroll: true });
            }

            returnFocusTo = null;
        }

        spotlightEl = null;
        calloutEl = null;
        targetSelector = null;
        lastKey = null;
        band = null;
    }

    return { show, hide };
})();
