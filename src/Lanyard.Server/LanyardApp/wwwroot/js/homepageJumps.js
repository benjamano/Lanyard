// The new homepage's jumps to its own sections ("See what's inside", "Get in touch", the footer's)
// glide there instead of cutting.
//
// Smooth scrolling is off for signed-out pages (lanyard-ui.css), because it would also animate
// Blazor's jump to the top of each newly opened page. So it's switched on only for the jump a click
// starts. The jump itself is still the browser's or Blazor's, which keep the address and Back right.
(function () {
    const root = document.documentElement;
    let timer = 0;

    function finish() {
        clearTimeout(timer);
        document.removeEventListener('scrollend', finish);
        root.style.scrollBehavior = '';
    }

    // Capture phase, so it's on before Blazor's own click handler scrolls.
    document.addEventListener('click', function (event) {
        // Any click ends the last jump's glide, so a link to another page never gets it.
        finish();

        const link = event.target instanceof Element ? event.target.closest('.npl a[href^="#"]') : null;
        const elsewhere = event.ctrlKey || event.metaKey || event.shiftKey || event.altKey;

        if (!link || elsewhere || matchMedia('(prefers-reduced-motion: reduce)').matches) {
            return;
        }

        root.style.scrollBehavior = 'smooth';
        document.addEventListener('scrollend', finish);
        // For a browser without scrollend, and a jump to where the page already is.
        timer = setTimeout(finish, 2000);
    }, true);
})();
