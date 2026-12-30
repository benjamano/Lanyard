// Drives a beat pulse widget between server updates, like musicPlayer.js's progress bar: the page
// anchors the song position when told it and moves it on itself with requestAnimationFrame, so
// Blazor only re-renders when something actually changes. Sets two things on the element:
//   --beat-phase  0 at each beat, rising to 1 just before the next
//   data-beat     which beat of the bar (1-4) it's on
// requestAnimationFrame doesn't run in a hidden tab, so the loop costs nothing there.

const states = new WeakMap();

const reducedMotion = () => window.matchMedia?.('(prefers-reduced-motion: reduce)').matches === true;

function frame(el) {
    const state = states.get(el);
    if (!state) {
        return;
    }

    state.raf = 0;

    // The widget re-renders its visual when it changes kiosk; a removed element's loop just ends.
    if (!el.isConnected) {
        states.delete(el);
        return;
    }

    if (!state.playing || !(state.bpm > 0)) {
        el.style.setProperty('--beat-phase', '1');
        el.removeAttribute('data-beat');
        return;
    }

    if (reducedMotion()) {
        // Keep checking, so the pulse comes back if reduced motion is switched off mid-song.
        el.style.setProperty('--beat-phase', '1');
        el.removeAttribute('data-beat');
        state.raf = requestAnimationFrame(() => frame(el));
        return;
    }

    const position = state.position + (performance.now() - state.anchor) / 1000;
    const beatLength = 60 / state.bpm;
    const sinceFirst = position - state.offset;
    const beats = sinceFirst / beatLength;
    const phase = beats - Math.floor(beats);
    const beatOfBar = ((Math.floor(beats) % 4) + 4) % 4 + 1;

    el.style.setProperty('--beat-phase', phase.toFixed(3));
    el.setAttribute('data-beat', String(beatOfBar));

    state.raf = requestAnimationFrame(() => frame(el));
}

/**
 * Starts or updates the pulse. position: seconds into the song when this was called;
 * offset: seconds to the first beat (0 when unknown).
 */
export function update(el, bpm, offset, position, playing) {
    if (!(el instanceof Element)) {
        return;
    }

    let state = states.get(el);
    if (!state) {
        state = { raf: 0 };
        states.set(el, state);
    }

    state.bpm = bpm;
    state.offset = offset || 0;
    state.position = position || 0;
    state.playing = playing;
    state.anchor = performance.now();

    if (state.raf) {
        cancelAnimationFrame(state.raf);
        state.raf = 0;
    }

    frame(el);
}

export function dispose(el) {
    const state = el && states.get(el);
    if (state?.raf) {
        cancelAnimationFrame(state.raf);
    }

    if (el) {
        states.delete(el);
    }
}
