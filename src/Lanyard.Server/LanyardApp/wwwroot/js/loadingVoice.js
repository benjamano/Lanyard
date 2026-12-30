// loadingVoice.js
// One page, one "Loading". Every loading placeholder (LySkeleton) used to be a status region, so
// a page that loaded in four parts was read out by a screen reader as "Loading" four times over.
// In the new look none of them is one. The page has a status region of its own
// (#ly-loading-voice, in App.razor), and this puts the word in it while a placeholder is showing
// and takes it out again once none is.
//
// It is done here, and not where the placeholders are drawn, because only the browser knows what
// can be seen. Fluent draws the tabs nobody is on as well, hidden. A placeholder in one of those
// must not be the one that speaks (My shifts opened on Time off: the My shifts tab's came first,
// and said nothing), and nothing is said for it either.
//
// A placeholder in a pop-up window is not this script's. While a window is open a screen reader
// is kept from everything outside it, this region included, so those are still status regions
// themselves (LySkeleton) and are passed over here.
//
// A plain script that runs with the page, like tabReveal.js: the first placeholders are in the
// page as it arrives.
(() => {
    const placeholders = document.getElementsByClassName('ly-skel');   // kept up to date by the browser
    let looking = false;
    let hush = 0;

    // Drawn, wherever on the page: not in a tab that isn't open, in a window that is closed, or
    // on a page that is still covered while it starts (bootCloak.js). A browser without
    // checkVisibility (Safari before 17.4) is asked the two things separately: a covered page
    // still has its boxes.
    const seen = one => one.checkVisibility
        ? one.checkVisibility({ visibilityProperty: true, checkVisibilityCSS: true })
        : one.getClientRects().length > 0 && getComputedStyle(one).visibility !== 'hidden';

    const look = () => {
        looking = false;

        // Found each time: a page that is swapped in whole brings a new one.
        const voice = document.getElementById('ly-loading-voice');

        if (!voice) {
            return;
        }

        const showing = [...placeholders].find(one => one.getAttribute('role') !== 'status' && seen(one));

        if (showing) {
            clearTimeout(hush);
            hush = 0;

            if (!voice.textContent) {
                // The placeholder's own word, which is "Loading" unless its page chose another.
                voice.textContent = showing.querySelector('.ly-sr-only')?.textContent.trim() || 'Loading';
            }
        } else if (voice.textContent && !hush) {
            // Not at once. A page that loads in stages swaps one placeholder for the next, and
            // that is still the one "Loading".
            hush = setTimeout(() => {
                hush = 0;
                voice.textContent = '';
            }, 1000);
        }
    };

    // Once a frame at most. Not at all while nothing is loading, unless the word is still there
    // to be taken back and isn't on its way out already.
    const ask = () => {
        if (looking) {
            return;
        }

        if (placeholders.length === 0 && (hush !== 0 || !document.getElementById('ly-loading-voice')?.textContent)) {
            return;
        }

        looking = true;
        requestAnimationFrame(look);
    };

    // Placeholders come and go with the page; a tab that is opened shows one that was already
    // there; and the cover comes off the page when it has started.
    new MutationObserver(ask).observe(document.documentElement, {
        subtree: true,
        childList: true,
        attributes: true,
        attributeFilter: ['hidden', 'data-app-booting'],
    });

    ask();
})();
