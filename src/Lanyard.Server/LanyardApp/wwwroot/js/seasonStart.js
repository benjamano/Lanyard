// seasonStart.js
// Puts the season's decorations on the page as it arrives. The page comes from the server with the
// season on .ly-shell (MainLayout); without this, the snow, holly and robin only turned up once the
// page was live and MainLayout had asked for them, a second or more after everything else.
// seasonalThemes.js places them behind the cover (bootCloak.js), checks them again as it comes off,
// and puts them back when Blazor draws the page again. The rest of the year this does nothing and fetches nothing.
(() => {
    const season = document.querySelector('.ly-shell[data-season]')?.dataset.season;

    if (season) {
        // The same address MainLayout imports, so both get the one module.
        import(new URL('js/seasonalThemes.js', document.baseURI).href)
            .then(module => module.start(season))
            .catch(() => { /* Only decoration, and MainLayout asks for it again. */ });
    }
})();
