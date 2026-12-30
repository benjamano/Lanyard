// errorStrip.js
// "Something went wrong" (the new look's #blazor-error-ui, in App.razor) is there for its Reload
// button. A window open over the page is a modal dialog, which stops everything outside it being
// pressed, the strip included; and a page that has stopped can't close its own window. In the
// phone app that left no way to reload at all.
//
// So while the strip is up, this looks at what a press on Reload would land on. If that isn't
// the strip, the strip is moved into a window of its own on top of the other one, which is the
// only place it can be pressed from. It goes on looking, and does the same again if another
// window opens over that one. With nothing open over the page it is left as it is, so the page
// behind can still be scrolled and read.
//
// A plain script with nothing to do with Blazor: it has to work when Blazor has stopped.
(() => {
    const strip = document.getElementById('blazor-error-ui');
    const reload = strip?.querySelector('.reload');

    // The classic look's bar along the bottom is left alone.
    if (!reload || !strip.classList.contains('ly-error-ui')) {
        return;
    }

    const home = strip.parentNode;
    let watch = 0;
    let top = null;   // the window the strip has been moved into, while it is in one
    let lifts = 0;    // how many times running that hasn't put Reload on top

    // Blazor shows it by setting this, and nothing else.
    const shown = () => strip.style.display === 'block';

    const stop = () => {
        clearInterval(watch);
        watch = 0;
    };

    // Back to the page, where it came from.
    const lower = () => {
        if (top) {
            const was = top;
            top = null;
            home.append(strip);
            was.remove();
        }
    };

    // A window is on top of the ones that opened before it, so a strip that has since been
    // covered gets a new one.
    const lift = () => {
        lower();

        const mine = document.createElement('dialog');
        top = mine;
        lifts++;
        mine.className = 'ly-error-top';
        mine.setAttribute('aria-label', 'Something went wrong');
        // Escape leaves it up: the page behind has stopped, and this is the way out of it.
        mine.addEventListener('cancel', event => event.preventDefault());
        // A browser closes it all the same when Escape is pressed again straight away. The strip
        // goes back to the page, where it can be seen, and the next look lifts it again.
        mine.addEventListener('close', () => {
            if (top === mine) {
                lower();
            }
        });
        document.body.append(mine);
        mine.append(strip);
        mine.showModal();
    };

    const check = () => {
        if (!shown()) {
            stop();
            lower();
            return;
        }

        const box = reload.getBoundingClientRect();

        // Not laid out yet.
        if (box.width === 0 || box.height === 0) {
            return;
        }

        // Under a window this is the window, wherever on the page the strip is drawn. Nothing
        // at all means Reload isn't on the screen yet. Two things are left on top, because they
        // have buttons of their own that must stay in reach: the connection strip (LyReconnect),
        // and in the phone app the shifts saved on the phone, shown while there is no signal
        // (lanyardMobile.js), when Reload would load nothing anyway.
        const hit = document.elementFromPoint(box.left + box.width / 2, box.top + box.height / 2);

        if (!hit || hit.closest('#components-reconnect-modal, #lanyard-saved-shifts')) {
            return;
        }

        if (strip.contains(hit)) {
            lifts = 0;
            return;
        }

        // Something that is back on top every time would have the strip blinking for ever, and
        // taking the keyboard with it. After a few goes in a row it is left where it is.
        if (lifts >= 8) {
            stop();
            return;
        }

        lift();
    };

    const start = () => {
        if (shown() && !watch) {
            // For as long as it is up: a window can be on its way up as the page stops, and one
            // can open over the strip after it has been lifted.
            watch = setInterval(check, 400);
            check();
        }
    };

    new MutationObserver(start).observe(strip, { attributes: true, attributeFilter: ['style'] });
})();
