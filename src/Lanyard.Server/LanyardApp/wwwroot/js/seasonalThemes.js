// Seasonal decorations for the staff app (Christmas snow and greenery, New Year fireworks, Halloween
// pumpkins).
// seasonStart.js calls start(season) as the page arrives, and MainLayout calls apply(season) once the
// page is live and whenever the resolved season changes; "none" tears everything down. Nothing here
// takes clicks except the holly, the robin and the party popper, and nothing is announced to screen
// readers (aria-hidden). Neither this nor the stylesheet is fetched until a season is actually shown.

// This script's own copy. The one MainLayout draws (lanyard-season-css) goes when Blazor draws the page
// again, and its replacement takes a moment to load.
const STYLESHEET_ID = "lanyard-season-css-kept";
const ROOT_ID = "lanyard-season";

let current = "none";
let teardown = null;

// The new look's layer of small things this was built on. Blazor draws it, so it can be swapped for a new one
// (a tab whose connection was dropped and resumed), and the decorations then need building again.
let builtOn = null;

// Whether MainLayout has taken over: until then this is the page as the server sent it.
let isLive = false;
let whenLive = null;

const isCovered = () => document.documentElement.hasAttribute("data-app-booting");

const reducedMotion = window.matchMedia("(prefers-reduced-motion: reduce)");

reducedMotion.addEventListener?.("change", () => {
    // Re-run the current season so animation starts or stops with the OS setting.
    const season = current;
    current = "none";
    draw(season);
});

// Blazor draws the whole page again when it goes live. The decorations are put on the new one in the
// same step, before the browser shows it, so they don't go away and come back.
const swaps = new MutationObserver(() => {
    const over = document.querySelector(".season-over");
    if (over && over !== builtOn) draw(current);
});

function ensureStylesheet() {
    if (document.getElementById(STYLESHEET_ID)) {
        return;
    }

    const link = document.createElement("link");
    link.id = STYLESHEET_ID;
    link.rel = "stylesheet";
    link.href = document.getElementById("lanyard-season-css")?.href ?? new URL("../css/seasonal-themes.css", import.meta.url).href;
    document.head.appendChild(link);
}

function createRoot() {
    const root = document.createElement("div");
    root.id = ROOT_ID;
    root.setAttribute("aria-hidden", "true");
    document.body.appendChild(root);
    return root;
}

export function start(season) {
    if (!isLive) draw(season);
}

export function apply(season) {
    isLive = true;
    draw(season);
    whenLive?.();
    whenLive = null;
}

function draw(season) {
    season = (season || "none").toLowerCase();

    const over = document.querySelector(".season-over");

    if (season === current && over === builtOn) {
        return;
    }

    builtOn = over;

    teardown?.();
    teardown = null;
    whenLive = null;
    swaps.disconnect();
    document.getElementById(ROOT_ID)?.remove();
    current = season;

    if (season === "none") {
        delete document.body.dataset.season;
        return;
    }

    ensureStylesheet();
    document.body.dataset.season = season;

    const root = createRoot();
    const builder = builders[season];

    if (builder) {
        teardown = builder(root, !reducedMotion.matches) ?? null;
    }

    if (over) {
        swaps.observe(over.closest(".ly-shell").parentNode, { childList: true });
    }
}

// --- Christmas ---------------------------------------------------------------------------------

// The classic look has falling snow over the page and nothing else, so reduced motion leaves it
// plain. The new look has decorations drawn by the page itself (SeasonPage.razor and
// SeasonScene.razor), and the snow falls behind them.
function buildChristmas(root, animate) {
    const back = document.querySelector(".season-back");

    if (!back) {
        return animate ? whenStyled(() => buildSnow(root)) : null;
    }

    return whenStyled(() => {
        const stops = [keepPlaced(root, animate)];

        if (animate) {
            stops.push(buildSnow(back), burstFromTicks(root, snowPiece));
        }

        return () => stops.forEach((stop) => stop());
    });
}

// Everything here measures the page, which means nothing until the stylesheet is in.
function whenStyled(build) {
    const link = document.getElementById(STYLESHEET_ID);

    if (link.sheet) {
        return build();
    }

    let stop = null;
    const start = () => { stop = build(); };

    link.addEventListener("load", start, { once: true });

    return () => {
        link.removeEventListener("load", start);
        stop?.();
    };
}

const CARDS = ".ly-card, .run-card, .fluent-card, .home-badge";
const CONTROLS = "a, button, input, select, textarea, label, img, svg, canvas, video, iframe, [role='button'], "
    // Their real controls are out of sight in shadow DOM.
    + "fluent-button, fluent-text-input, fluent-textarea, fluent-number-input, fluent-dropdown, fluent-combobox, fluent-switch, fluent-checkbox, fluent-radio, fluent-slider";

const overlaps = (a, b) => a.left < b.right && a.right > b.left && a.top < b.bottom && a.bottom > b.top;

// Text or a control under this spot? Only looks inside elements that reach it, so it stays cheap on
// a page with thousands of them.
function isTaken(element, spot) {
    for (const node of element.childNodes) {
        if (node.nodeType === Node.TEXT_NODE) {
            if (node.data.trim()) {
                const range = document.createRange();
                range.selectNodeContents(node);
                if ([...range.getClientRects()].some((rect) => overlaps(rect, spot))) return true;
            }
        } else if (node.nodeType === Node.ELEMENT_NODE && !node.matches(".season-over, .season-ground, .season-scene, link, script, style")) {
            const rect = node.getBoundingClientRect();
            const empty = rect.width === 0 && rect.height === 0;

            if (!empty && !overlaps(rect, spot)) continue;
            if (!empty && node.matches(CONTROLS) && !node.matches(CARDS)) return true;
            if (isTaken(node, spot)) return true;
        }
    }

    return false;
}

// Finds the holly or the popper, the robin and the forest or the town their places, and finds them again whenever the page
// changes. Nothing is ever put over text or a control: if there's no clear spot, it isn't shown.
function keepPlaced(root, animate) {
    const GAP = 40;
    // Asks that come and go above the page, and aren't part of it.
    const PROMPTS = ".feedback-prompt, .install-prompt";
    let area = null;
    let frame = 0;
    let timer = 0;
    let lastRun = 0;
    const settledBy = performance.now() + 1500;
    let perch = null;
    let perchPath = "";
    let flight = null;

    function cards() {
        const limit = area.getBoundingClientRect().top - area.scrollTop + area.clientHeight * 1.5;

        return [...area.querySelectorAll(CARDS)].filter((card) => {
            if (card.parentElement.closest(CARDS) || card.closest(`${PROMPTS}, dialog, fluent-dialog, [popover]`)) return false;
            const rect = card.getBoundingClientRect();
            return rect.width >= 120 && rect.height >= 48 && rect.top < limit && (isCovered() || getComputedStyle(card).visibility !== "hidden");
        });
    }

    function put(element, origin, left, top) {
        // "translate", not "transform": a transform is turned by the holly's tilt and lands elsewhere.
        const place = `${Math.round(left - origin.left)}px ${Math.round(top - origin.top)}px`;
        if (element.style.translate !== place) element.style.translate = place;
        element.classList.add("is-placed");
    }

    // Back to the top as well as out of sight: left where it was, it would keep a page that has
    // since got shorter scrolling down to it.
    function takeAway(element) {
        element.getAnimations({ subtree: true }).forEach((animation) => animation.cancel());
        element.classList.remove("is-placed");
        element.style.translate = "";
    }

    function placeHolly(holly, origin, found) {
        // Cards have less room inside them on a phone, so it hangs higher and further in.
        const isPhone = area.clientWidth < 700;
        const inset = isPhone ? 5 : 11;
        const lift = isPhone ? 17 : 13;

        for (const card of found.slice(0, 4)) {
            const rect = card.getBoundingClientRect();
            const left = rect.left - inset;
            const top = rect.top - lift;

            // It hangs at an angle, so its low left half and high right half are checked apart: a
            // card's title often sits just under the one and beside the other.
            const lower = { left: left - 1, right: left + 33, top: top + 4, bottom: top + 31 };
            const upper = { left: left + 22, right: left + 48, top: top - 8, bottom: top + 22 };

            if (left >= area.getBoundingClientRect().left && !isTaken(area, lower) && !isTaken(area, upper)) {
                put(holly, origin, left, top);
                return card;
            }
        }

        takeAway(holly);
        return null;
    }

    function perchSpot(robin, card) {
        const width = robin.offsetWidth;
        const rect = card.getBoundingClientRect();
        const left = rect.right - Math.max(rect.width * 0.12, 18) - width;
        return { left, right: left + width, top: rect.top - width * 54 / 64 + 1, bottom: rect.top + 1 };
    }

    function canPerch(robin, card) {
        const spot = perchSpot(robin, card);
        return spot.top >= area.getBoundingClientRect().top - area.scrollTop && !isTaken(area, spot);
    }

    // A different card each day, and not the same one on every page. Stays where it is while the
    // page changes around it, for as long as that card still has room.
    function placeRobin(robin, origin, found, hollyCard) {
        const hasRoom = (card) => canPerch(robin, card);

        if (perchPath !== location.pathname) {
            perch = null;
            perchPath = location.pathname;
        }

        if (!perch || !found.includes(perch) || !hasRoom(perch)) {
            const free = found.slice(0, 12).filter(hasRoom);
            const others = free.filter((card) => card !== hollyCard);
            const choices = others.length ? others : free;
            const now = new Date();
            const day = Math.floor((now.getTime() - now.getTimezoneOffset() * 60000) / 86400000);
            const page = [...perchPath].reduce((sum, letter) => sum + letter.charCodeAt(0), 0);

            perch = choices[(day + page) % choices.length] ?? null;

            // On its way to a card that's gone, or on a page that has.
            robin.getAnimations({ subtree: true }).forEach((animation) => animation.cancel());
        }

        if (perch) {
            const { left, top } = perchSpot(robin, perch);
            put(robin, origin, left, top);
        } else {
            takeAway(robin);
        }
    }

    // At the end of a page that scrolls, and along the bottom of the window on one with room to
    // spare. A page that fills the window exactly (Chat, the rota) has no end to put it at, and
    // it must never be what makes a page scroll.
    function placeForest(ground) {
        const style = getComputedStyle(area);
        const bounds = area.getBoundingClientRect();
        const below = parseFloat(style.paddingBottom);
        const padding = parseFloat(style.paddingTop) + below;
        let end = 0;
        let flowEnd = 0;
        let fillsWindow = false;

        for (const child of area.children) {
            if (child === ground || child.matches(".season-over")) continue;
            const rect = child.getBoundingClientRect();
            if (rect.height > 0 && getComputedStyle(child).position !== "fixed") {
                const bottom = rect.bottom - bounds.top + area.scrollTop;
                end = Math.max(end, bottom);
                // Chat on a phone grows down over the page's padding with a negative margin.
                flowEnd = Math.max(flowEnd, bottom + parseFloat(getComputedStyle(child).marginBottom));
                fillsWindow ||= rect.height >= area.clientHeight - padding - 8 && rect.height <= area.clientHeight + 8;
            }
        }

        // Sizes as in seasonal-themes.css. The small one also does for a page with only a little room.
        const spare = area.clientHeight - end;
        const scrolls = area.clientHeight - flowEnd < below - 8;
        const small = window.innerWidth < 768 || (!scrolls && spare < 150 + 16);
        const height = small ? 96 : 150;

        // A page made to fill the window still scrolls when a prompt has pushed it down.
        const fit = fillsWindow && area.querySelector(PROMPTS)?.offsetHeight ? null : scrolls ? "end" : spare >= height + 8 ? "floor" : null;

        if (!fit) {
            delete ground.dataset.fit;
            return;
        }

        const margin = `${fit === "end" ? GAP : Math.floor(spare - height)}px -${style.paddingRight} -${style.paddingBottom} -${style.paddingLeft}`;
        if (ground.style.margin !== margin) ground.style.margin = margin;
        ground.dataset.size = small ? "small" : "full";
        ground.dataset.fit = fit;
    }

    const resizes = new ResizeObserver(later);
    const changes = new MutationObserver((records) => {
        // Words that change where they are only matter over Home's picture.
        if (records.some(({ type, target }) => type === "characterData"
            ? target.parentElement?.closest(".has-scene")
            : !target.closest?.(".season-back, .season-sky"))) later();
    });

    // The hills' falling snow keeps time with the page, so a redrawn one carries on where it was.
    function keepFalling() {
        for (const fall of document.querySelectorAll(".season-fall svg")) {
            for (const animation of fall.getAnimations()) {
                if (animation.startTime !== 0) animation.startTime = 0;
            }
        }
    }

    function place() {
        frame = 0;

        keepFalling();
        dimBehindText();
        lastRun = performance.now();

        const current = document.querySelector(".ly-shell:not(.ly-shell--bare) .ly-content");
        const over = current?.querySelector(".season-over");
        const ground = current?.querySelector(".season-ground");

        if (!over || !ground) return;

        if (area !== current) {
            area = current;
            resizes.disconnect();
            resizes.observe(area);
        }

        // Watching one that's already watched does nothing, and ones that have gone are forgotten.
        for (const child of area.children) {
            if (child !== ground && child !== over) resizes.observe(child);
        }

        placeForest(ground);

        const origin = over.getBoundingClientRect();
        const found = cards();
        const hollyCard = placeHolly(over.querySelector(".season-holly, .season-popper"), origin, found);
        const robin = over.querySelector(".season-robin");
        if (robin) placeRobin(robin, origin, found, hollyCard);
    }

    // Before the next paint, so nothing is seen out of place, but no more than ten times a second
    // on a page that never stops changing. One that has just been drawn is still filling in, and
    // waits for nothing.
    function later() {
        if (frame || timer) return;

        const now = performance.now();
        const wait = now < settledBy ? 0 : 100 - (now - lastRun);

        if (wait > 0) {
            timer = window.setTimeout(() => {
                timer = 0;
                frame = requestAnimationFrame(place);
            }, wait);
        } else {
            frame = requestAnimationFrame(place);
        }
    }

    // Clicked, the robin flies to another card on the screen, or just hops up and down again if
    // there's nowhere else to sit.
    function flyAway(robin) {
        if (flight?.playState === "running" || !perch?.isConnected) return;

        const view = area.getBoundingClientRect();
        const others = cards().filter((card) => {
            const spot = perchSpot(robin, card);
            return card !== perch && spot.top >= view.top && spot.bottom <= view.bottom && canPerch(robin, card);
        });

        const from = perchSpot(robin, perch);
        perch = others[Math.floor(Math.random() * others.length)] ?? perch;
        const to = perchSpot(robin, perch);
        put(robin, area.querySelector(".season-over").getBoundingClientRect(), to.left, to.top);

        const x = from.left - to.left;
        const y = from.top - to.top;
        const distance = Math.hypot(x, y);
        // Never above the top of the page area, where it would be cut off.
        const climb = Math.min(24 + distance * 0.18, Math.max(12, Math.min(from.top, to.top) - view.top));
        const duration = 600 + Math.min(distance, 900) * 0.9;

        // It keeps facing the way it flew. The drawing faces right.
        if (Math.abs(x) > 4) robin.style.scale = x > 0 ? "-1 1" : "";

        const steps = Array.from({ length: 17 }, (_, i) => {
            const t = i / 16;
            const along = t * t * (3 - 2 * t);
            const up = 4 * climb * t * (1 - t);
            return { offset: t, translate: `${x * (1 - along)}px ${y * (1 - along) - up}px` };
        });

        flutter(robin, duration);
        // Added to where it now belongs, so it still lands there if the page moves meanwhile.
        flight = robin.animate(steps, { duration, composite: "add" });

        // It passes over things that are there to be clicked.
        robin.classList.add("is-flying");
        flight.onfinish = flight.oncancel = () => robin.classList.remove("is-flying");
    }

    function onClick(event) {
        const robin = event.target.closest?.(".season-robin");
        const holly = event.target.closest?.(".season-holly");
        const popper = event.target.closest?.(".season-popper");

        if (robin) flyAway(robin);
        if (holly) shakeHolly(holly, root);
        if (popper) pop(popper, root);
    }

    // Every few seconds the robin does one small thing. Set off from here rather than looped in the
    // stylesheet, so nothing is running in between.
    let restless = 0;

    function fidget() {
        restless = window.setTimeout(fidget, 2500 + Math.random() * 4000);

        const robin = area?.querySelector(".season-robin.is-placed");

        if (document.hidden || !robin || flight?.playState === "running") return;

        const spot = robin.getBoundingClientRect();
        const view = area.getBoundingClientRect();

        if (spot.bottom > view.top && spot.top < view.bottom) {
            FIDGETS[Math.floor(Math.random() * FIDGETS.length)](robin);
        }
    }

    if (animate) {
        document.addEventListener("click", onClick);
        if (current === "christmas") restless = window.setTimeout(fidget, 1500);
    }

    // Placed while the page is still covered, so it isn't kept waiting, and checked once it's shown.
    const uncovered = new MutationObserver(() => {
        if (!isCovered()) {
            uncovered.disconnect();
            later();
        }
    });

    if (isCovered()) uncovered.observe(document.documentElement, { attributes: true, attributeFilter: ["data-app-booting"] });

    changes.observe(document.querySelector(".ly-shell"), { childList: true, characterData: true, subtree: true });
    place();

    return () => {
        document.removeEventListener("click", onClick);
        window.clearTimeout(restless);
        cancelAnimationFrame(frame);
        window.clearTimeout(timer);
        resizes.disconnect();
        changes.disconnect();
        uncovered.disconnect();

        document.querySelectorAll(".season-over > *").forEach((element) => takeAway(element));
        document.querySelectorAll(".season-ground").forEach((element) => delete element.dataset.fit);
    };
}

// --- What the robin does (its parts are in SeasonalArt.cs) ---

function blink(robin) {
    robin.querySelector(".robin-eye").animate({ transform: ["none", "scaleY(0.1)", "none"] }, 180);
}

function flickTail(robin) {
    robin.querySelector(".robin-tail").animate(
        { transform: ["none", "rotate(22deg)", "rotate(-6deg)", "rotate(16deg)", "none"] }, 420);
}

function hop(robin) {
    robin.firstElementChild.animate(
        [
            { transform: "none", easing: "ease-out" },
            { transform: "translateY(-5px)", easing: "ease-in", offset: 0.45 },
            { transform: "translateY(0) scaleY(0.92)", offset: 0.85 },
            { transform: "none" },
        ],
        { duration: 300, iterations: 2 });
    flickTail(robin);
}

// Down and up on its feet, the way robins do.
function bob(robin) {
    robin.firstElementChild.animate(
        { transform: ["none", "scaleY(0.88) rotate(5deg)", "none"] },
        { duration: 260, iterations: 2, easing: "ease-in-out" });
    blink(robin);
}

function lookRound(robin) {
    robin.firstElementChild.animate(
        [{ scale: "1 1", offset: 0 }, { scale: "1 1", offset: 0.04 }, { scale: "-1 1", offset: 0.08 }, { scale: "-1 1", offset: 0.93 }, { scale: "1 1", offset: 1 }],
        1500);
    window.setTimeout(() => blink(robin), 700);
}

const FIDGETS = [hop, bob, lookRound, flickTail, blink];

function flutter(robin, duration) {
    const beat = 110;

    robin.firstElementChild.getAnimations().forEach((animation) => animation.cancel());
    robin.querySelector(".robin-wing").animate(
        { transform: ["rotate(-25deg)", "rotate(95deg)"] },
        { duration: beat, iterations: Math.max(2, Math.round(duration / beat / 2) * 2), direction: "alternate" });
    robin.querySelector(".robin-legs").animate({ opacity: [1, 0, 0, 1] }, duration);
    // Settles on landing.
    robin.firstElementChild.animate(
        { transform: ["none", "scaleY(0.86) rotate(4deg)", "none"] }, { duration: 260, delay: duration });
}

// Clicked, the holly shakes, and drops some of its berries with a little snow. It's left as it was.
function shakeHolly(holly, root) {
    if (holly.getAnimations().length) return;

    holly.animate({ rotate: ["-20deg", "-6deg", "-32deg", "-10deg", "-27deg", "-17deg", "-20deg"] }, { duration: 620, easing: "ease-in-out" });

    const rect = holly.getBoundingClientRect();
    const puff = createPuff(root, rect.left + rect.width / 2, rect.top + rect.height * 0.6);
    const flying = [];

    for (let i = 0; i < 14; i++) {
        const isBerry = i < 4;
        const size = isBerry ? 6 : 2.5 + Math.random() * 2.5;
        const piece = createPiece(puff, size);
        if (isBerry) piece.className = "season-berry";
        else piece.style.background = "currentColor";

        const start = (Math.random() - 0.5) * rect.width * 0.7;
        const drift = (Math.random() - 0.5) * (isBerry ? 70 : 46);
        const rise = isBerry ? 10 + Math.random() * 14 : 4;
        const drop = isBerry ? 70 + Math.random() * 30 : 34 + Math.random() * 30;

        // Berries jump, then fall faster and faster. Snow only sinks.
        const steps = Array.from({ length: 11 }, (_, k) => {
            const t = k / 10;
            const y = isBerry ? -4 * rise * t * (1 - t) + drop * t * t : drop * t;
            return { offset: t, transform: `translate(${start + drift * t}px, ${y}px)`, opacity: t > 0.65 ? (1 - t) / 0.35 : 1 };
        });

        flying.push(piece.animate(steps, { duration: isBerry ? 850 : 1100, delay: Math.random() * 180, fill: "both" }).finished);
    }

    Promise.allSettled(flying).then(() => puff.remove());
}

function createPuff(root, x, y) {
    const puff = document.createElement("div");
    puff.className = "season-puff";
    puff.style.left = `${x}px`;
    puff.style.top = `${y}px`;
    root.appendChild(puff);
    return puff;
}

function createPiece(puff, size) {
    const piece = document.createElement("span");
    piece.style.cssText = `width:${size}px;height:${size}px;left:${-size / 2}px;top:${-size / 2}px`;
    puff.appendChild(piece);
    return piece;
}

// What comes off a ticked box: six snowflakes and a little snow at Christmas, paper at New Year. The
// snowflake is six of Lanyard's own marks, as in SeasonalArt.cs.
const ARM = '<path d="M22 8H40L84 94H66Z"/><path d="M46 56L55 74L44 94H26Z"/>';
const FLAKE_SVG = `<svg viewBox="-100 -100 200 200" focusable="false">${[0, 60, 120, 180, 240, 300]
    .map((turn) => `<g transform="rotate(${turn}) translate(0 10) rotate(15.6) scale(.92) translate(-31 -8)">${ARM}</g>`)
    .join("")}</svg>`;

function snowPiece(puff, i) {
    const piece = createPiece(puff, i < 6 ? 13 : 3 + Math.random() * 2.5);
    if (i < 6) piece.innerHTML = FLAKE_SVG;
    else piece.style.background = "currentColor";
    return piece;
}

function paperPiece(puff, i) {
    const piece = createPiece(puff, 5);
    piece.className = `season-paper season-paper--${i % 4}`;
    if (i % 3 === 0) piece.style.height = "11px";
    return piece;
}

// Ticking a job off a checklist knocks a little of the season off the box.
function burstFromTicks(root, makePiece) {
    function onChange(event) {
        const box = event.target;

        if (!box.matches?.(".run-check") || !box.checked) {
            return;
        }

        const rect = box.getBoundingClientRect();
        const puff = createPuff(root, rect.left + rect.width / 2, rect.top + rect.height / 2);
        const flying = [];

        for (let i = 0; i < 18; i++) {
            const isEven = i < 6;
            const angle = (isEven ? i * 60 - 82 : Math.random() * 360) * Math.PI / 180;
            const distance = isEven ? 46 : 26 + Math.random() * 34;
            const drop = isEven ? 30 : 44;
            const spin = Math.random() * 90 - 45;
            const x = Math.cos(angle) * distance;
            const y = Math.sin(angle) * distance;

            const piece = makePiece(puff, i);

            // Out fast, then falling: the same curve all the way, sampled.
            const steps = [0, 0.1, 0.2, 0.35, 0.55, 0.75, 1].map((t) => {
                const out = 1 - Math.pow(1 - Math.min(1, t / 0.75), 4);
                return {
                    offset: t,
                    transform: `translate(${x * out}px, ${y * out + drop * t * t}px) rotate(${spin * out}deg) scale(${Math.min(1, 0.4 + out)})`,
                    opacity: t > 0.55 ? (1 - t) / 0.45 : 1,
                };
            });

            flying.push(piece.animate(steps, { duration: 900, easing: "linear", fill: "forwards" }).finished);
        }

        Promise.allSettled(flying).then(() => puff.remove());
    }

    document.addEventListener("change", onChange);

    return () => document.removeEventListener("change", onChange);
}

// Kept when the page is drawn again, so the snow carries on falling instead of starting afresh.
let fallen = [];

function buildSnow(root) {
    const canvas = document.createElement("canvas");
    canvas.className = "season-snow";
    root.appendChild(canvas);

    const ctx = canvas.getContext("2d");
    let width = 0;
    let height = 0;
    let flakes = fallen;
    let frame = 0;
    let last = 0;

    function makeFlake(randomY) {
        const radius = 1 + Math.random() * 2.4;
        return {
            x: Math.random() * width,
            y: randomY ? Math.random() * height : -radius * 2,
            r: radius,
            // Bigger flakes fall faster, which is what gives the field a sense of depth.
            speed: 18 + radius * 14 + Math.random() * 10,
            drift: 6 + Math.random() * 14,
            phase: Math.random() * Math.PI * 2,
            alpha: 0.55 + Math.random() * 0.4,
        };
    }

    function resize() {
        const dpr = Math.min(window.devicePixelRatio || 1, 2);
        width = root.clientWidth;
        height = root.clientHeight;
        canvas.width = Math.round(width * dpr);
        canvas.height = Math.round(height * dpr);
        canvas.style.width = `${width}px`;
        canvas.style.height = `${height}px`;
        ctx.setTransform(dpr, 0, 0, dpr, 0, 0);

        const target = width < 600 ? 30 : 60;
        while (flakes.length < target) flakes.push(makeFlake(true));
        flakes.length = target;
    }

    function draw(now) {
        frame = requestAnimationFrame(draw);

        // Clamp the step so a tab that was in the background doesn't teleport every flake.
        const dt = Math.min((now - (last || now)) / 1000, 0.05);
        last = now;

        const dark = document.body.dataset.theme === "dark";
        // White on a white card is invisible, so light mode gets a pale blue flake instead.
        const colour = dark ? "255, 255, 255" : "150, 185, 220";

        ctx.clearRect(0, 0, width, height);

        for (const flake of flakes) {
            flake.y += flake.speed * dt;
            flake.phase += dt;
            const x = flake.x + Math.sin(flake.phase) * flake.drift;

            if (flake.y - flake.r > height) {
                Object.assign(flake, makeFlake(false));
            }

            ctx.beginPath();
            ctx.fillStyle = `rgba(${colour}, ${flake.alpha})`;
            ctx.arc(x, flake.y, flake.r, 0, Math.PI * 2);
            ctx.fill();
        }
    }

    function start() {
        if (!frame) {
            last = 0;
            frame = requestAnimationFrame(draw);
        }
    }

    function stop() {
        cancelAnimationFrame(frame);
        frame = 0;
    }

    function onVisibility() {
        document.hidden ? stop() : start();
    }

    // The page area also changes size when the menu is hidden or shown.
    const resizes = new ResizeObserver(resize);

    resize();
    resizes.observe(root);
    document.addEventListener("visibilitychange", onVisibility);
    if (!document.hidden) start();

    return () => {
        stop();
        fallen = flakes;
        resizes.disconnect();
        document.removeEventListener("visibilitychange", onVisibility);
        canvas.remove();
    };
}

// --- New Year ----------------------------------------------------------------------------------

// The new look only: the classic one is left as it is.
function buildNewYear(root, animate) {
    if (!document.querySelector(".season-over")) {
        return null;
    }

    return whenStyled(() => {
        const stops = [keepPlaced(root, animate), keepClocks()];

        if (animate) {
            stops.push(burstFromTicks(root, paperPiece), setOffFireworks());
        }

        return () => stops.forEach((stop) => stop());
    });
}

// Clicked, the popper kicks back and throws paper up and away from the card it's on.
function pop(popper, root) {
    if (popper.getAnimations().length) return;

    popper.animate({ rotate: ["0deg", "-14deg", "4deg", "0deg"], scale: ["1", "0.94", "1.04", "1"] }, { duration: 460, easing: "ease-out" });

    const rect = popper.getBoundingClientRect();
    const puff = createPuff(root, rect.left + rect.width * 0.55, rect.top + rect.height * 0.35);
    const flying = [];

    for (let i = 0; i < 24; i++) {
        const piece = paperPiece(puff, i);
        const angle = (-100 + Math.random() * 85) * Math.PI / 180;
        const distance = 60 + Math.random() * 100;
        const spin = Math.random() * 720 - 360;

        const steps = Array.from({ length: 13 }, (_, k) => {
            const t = k / 12;
            const out = 1 - Math.pow(1 - t, 3);
            const flutter = Math.sin(t * 7 + i) * 5 * t;
            return {
                offset: t,
                transform: `translate(${Math.cos(angle) * distance * out + flutter}px, ${Math.sin(angle) * distance * out + 130 * t * t}px) rotate(${spin * t}deg)`,
                opacity: t > 0.7 ? (1 - t) / 0.3 : 1,
            };
        });

        flying.push(piece.animate(steps, { duration: 1500 + Math.random() * 500, fill: "both" }).finished);
    }

    Promise.allSettled(flying).then(() => puff.remove());
}

// A lit window or the clock's face behind text would make it harder to read, so it goes dark.
function dimBehindText() {
    for (const scene of document.querySelectorAll(".season-scene")) {
        for (const light of scene.querySelectorAll(".season-lit")) {
            const rect = light.getBoundingClientRect();
            const near = { left: rect.left - 2, right: rect.right + 2, top: rect.top - 2, bottom: rect.bottom + 2 };
            (light.closest(".season-clock") ?? light).classList.toggle("is-behind", rect.width > 0 && isTaken(scene.parentElement, near));
        }
    }
}

// The church clocks tell the time at the venue. Set each minute, and again when one is drawn.
function keepClocks() {
    const format = new Intl.DateTimeFormat("en-GB", { timeZone: "Europe/London", hour: "numeric", minute: "numeric", hourCycle: "h23" });
    let timer = 0;

    function set() {
        const parts = Object.fromEntries(format.formatToParts(new Date()).map((part) => [part.type, Number(part.value)]));
        const turn = (hand, degrees) => document.querySelectorAll(hand).forEach((element) => {
            const value = `rotate(${degrees} 0 -85)`;
            if (element.getAttribute("transform") !== value) element.setAttribute("transform", value);
        });

        turn(".season-hour", (parts.hour % 12) * 30 + parts.minute / 2);
        turn(".season-minute", parts.minute * 6);
    }

    function tick() {
        window.clearTimeout(timer);
        if (document.hidden) return;
        set();
        timer = window.setTimeout(tick, 60000 - Date.now() % 60000 + 50);
    }

    const changes = new MutationObserver((records) => {
        if (records.some((record) => [...record.addedNodes].some((node) => node.querySelector?.(".season-clock")))) set();
    });

    changes.observe(document.querySelector(".ly-shell"), { childList: true, subtree: true });
    document.addEventListener("visibilitychange", tick);
    tick();

    return () => {
        window.clearTimeout(timer);
        changes.disconnect();
        document.removeEventListener("visibilitychange", tick);
    };
}

// Sixteen rays, long and short in turn, with a spark at the tip of each long one.
const FIREWORK_SVG = `<svg viewBox="-100 -100 200 200" focusable="false">${Array.from({ length: 16 }, (_, i) => {
    const long = i % 2 === 0;
    return `<g transform="rotate(${i * 22.5})"><path d="M0 -28L3.7 ${long ? -76 : -53}A3.7 3.7 0 0 1 -3.7 ${long ? -76 : -53}Z"/>${long ? '<circle cy="-94" r="4.3"/>' : ""}</g>`;
}).join("")}</svg>`;

let strike = null;

// Called by MainLayout as the new year starts: a few in a row, still one after the other.
export function strikeMidnight() {
    strike?.();
}

// Fireworks behind the town on Home and at the end of a page. For people with photosensitive
// epilepsy each one is small, opens over most of a second, fades slowly and never flashes, and no
// more than one goes up a second however fast someone clicks. Only a piece's transform and opacity
// change, so the phone's graphics chip does the work, and nothing runs while the tab is hidden or
// the town is out of sight.
function setOffFireworks() {
    const SHORTEST_GAP = 1000;
    // Where seasonal-themes.css swaps the small town for the full one.
    const WIDE = 1040;
    const timers = new Set();
    let next = 0;
    let last = -SHORTEST_GAP;
    let count = 0;
    let turn = 0;

    function wait(action, delay) {
        const timer = window.setTimeout(() => {
            timers.delete(timer);
            action();
        }, delay);
        timers.add(timer);
        return timer;
    }

    // Clear sky: above the roofs, or lower down beside them, with nothing written there and no one's
    // shift drawn across it. The town's sizes are as in seasonal-themes.css.
    function findSpot(sky, radius) {
        const rect = sky.getBoundingClientRect();
        const host = sky.closest(".season-scene")?.parentElement;
        const wide = rect.width >= WIDE;
        const from = host && wide ? rect.width * 0.5 : 0;
        const highest = radius * 0.8;
        const street = sky.parentElement.querySelector(".season-street")?.getBoundingClientRect().height ?? 0;
        const shifts = host ? [...host.querySelectorAll(".hs-bar")].map((bar) => bar.getBoundingClientRect()) : [];

        for (let i = 0; i < 20; i++) {
            const x = from + radius + Math.random() * (rect.width - from - radius * 2);
            const isOverTown = !host || x > rect.width - (wide ? 470 : 205) - radius;
            const clearance = !host ? rect.height * 0.6 : street + (isOverTown ? (wide ? 80 : 46) : radius + 4);
            const lowest = Math.max(highest, rect.height - clearance);
            // Every other try as low as it can go: on a phone that strip is often all that's clear.
            const y = i % 2 ? lowest : highest + Math.random() * (lowest - highest);
            const spot = { left: rect.left + x - radius, right: rect.left + x + radius, top: rect.top + y - radius, bottom: rect.top + y + radius };

            if (!host || (!shifts.some((shift) => overlaps(shift, spot)) && !isTaken(host, spot))) return { x, y };
        }

        return null;
    }

    // Whether one went up: not if the sky is out of sight or full, or the last was a moment ago.
    function launch(sky) {
        const now = performance.now();
        const rect = sky.getBoundingClientRect();
        const view = sky.closest(".ly-content")?.getBoundingClientRect();

        if (document.hidden || now - last < SHORTEST_GAP || !rect.width || !view || rect.bottom < view.top || rect.top > view.bottom) return false;

        const radius = sky.closest(".season-ground") ? 30 : rect.width >= WIDE ? 36 : 23;
        const spot = findSpot(sky, radius);

        if (!spot) return false;

        last = now;

        const rocket = document.createElement("span");
        rocket.className = "season-rocket";
        rocket.style.left = `${spot.x}px`;
        rocket.style.top = `${spot.y}px`;
        sky.appendChild(rocket);

        const burst = document.createElement("span");
        burst.className = `season-firework${++count % 3 === 0 ? " season-firework--gold" : ""}`;
        burst.style.cssText = `left:${spot.x - radius}px;top:${spot.y - radius}px;width:${radius * 2}px;height:${radius * 2}px`;
        burst.innerHTML = FIREWORK_SVG;
        sky.appendChild(burst);

        const rise = 1000;
        const climb = rocket.animate(
            [{ transform: `translateY(${rect.height - spot.y}px)`, opacity: 0.9 }, { transform: "none", opacity: 0.5 }],
            { duration: rise, easing: "cubic-bezier(.2,.6,.4,1)", fill: "both" });
        const opening = burst.animate(
            [
                { transform: "scale(0.08)", opacity: 0, easing: "cubic-bezier(.1,.7,.3,1)" },
                { transform: "scale(0.82)", opacity: 0.9, offset: 0.24 },
                { transform: "scale(0.94)", opacity: 0.85, offset: 0.55 },
                { transform: "scale(1)", opacity: 0 },
            ],
            { duration: 3600, delay: rise, fill: "both" });

        climb.finished.then(() => rocket.remove(), () => rocket.remove());
        opening.finished.then(() => burst.remove(), () => burst.remove());
        return true;
    }

    // The greeting and the end of the page take turns. If one can't have it, the other does.
    function launchNext() {
        const all = [...document.querySelectorAll(".season-sky")];
        turn++;
        all.some((_, i) => launch(all[(turn + i) % all.length]));
    }

    function schedule(delay) {
        window.clearTimeout(next);
        timers.delete(next);
        next = document.hidden ? 0 : wait(() => {
            launchNext();
            schedule(7000 + Math.random() * 4000);
        }, delay);
    }

    // The picture on Home sends one up when it's clicked anywhere there's nothing to press.
    function onClick(event) {
        const host = event.target.closest?.(".has-scene");
        if (host && !event.target.closest(CONTROLS)) launch(host.querySelector(".season-sky"));
    }

    const onVisibility = () => schedule(2000);

    strike = () => {
        for (let i = 0; i < 6; i++) wait(launchNext, i * 1500);
    };

    document.addEventListener("click", onClick);
    document.addEventListener("visibilitychange", onVisibility);

    // Not before the page is live: one that had just gone up would be lost when it's drawn again.
    if (isLive) schedule(1200);
    else whenLive = () => schedule(1200);

    return () => {
        strike = null;
        timers.forEach((timer) => window.clearTimeout(timer));
        document.removeEventListener("click", onClick);
        document.removeEventListener("visibilitychange", onVisibility);
        document.querySelectorAll(".season-sky").forEach((sky) => sky.replaceChildren());
    };
}

// --- Halloween ---------------------------------------------------------------------------------

// Original artwork: a squat pumpkin with a carved face. The face is a separate group so CSS can
// make the candle inside flicker.
const PUMPKIN_SVG = `
<svg viewBox="0 0 120 100" xmlns="http://www.w3.org/2000/svg" focusable="false">
  <path d="M58 18 C57 10 60 4 67 2 L69 6 C64 8 63 12 64 18 Z" fill="#5b7a2e"/>
  <ellipse cx="34" cy="58" rx="28" ry="36" fill="#e46f12"/>
  <ellipse cx="86" cy="58" rx="28" ry="36" fill="#e46f12"/>
  <ellipse cx="60" cy="58" rx="30" ry="40" fill="#f2861d"/>
  <path d="M60 19 C52 40 52 78 60 97 M60 19 C68 40 68 78 60 97" stroke="#c95c0b" stroke-width="2" fill="none" opacity="0.6"/>
  <g class="season-pumpkin-face">
    <path d="M30 46 L44 34 L48 52 Z"/>
    <path d="M90 46 L76 34 L72 52 Z"/>
    <path d="M56 56 L60 48 L64 56 Z"/>
    <path d="M26 66 C40 86 80 86 94 66 L86 70 L80 64 L72 72 L64 66 L56 72 L48 66 L40 72 L34 64 Z"/>
  </g>
</svg>`;

const BAT_SVG = `
<svg viewBox="0 0 100 40" xmlns="http://www.w3.org/2000/svg" focusable="false">
  <path d="M50 14 C46 14 45 10 46 7 L48 10 L52 10 L54 7 C55 10 54 14 50 14 Z
           M47 14 C40 10 30 6 18 8 C24 12 24 18 20 22 C26 20 32 22 34 28 C38 22 44 20 47 22 Z
           M53 14 C60 10 70 6 82 8 C76 12 76 18 80 22 C74 20 68 22 66 28 C62 22 56 20 53 22 Z
           M47 14 L53 14 L53 24 C51 27 49 27 47 24 Z"/>
</svg>`;

function buildHalloween(root, animate) {
    const patch = document.createElement("div");
    patch.className = "season-pumpkins";
    patch.innerHTML =
        `<span class="season-pumpkin season-pumpkin-small">${PUMPKIN_SVG}</span>` +
        `<span class="season-pumpkin">${PUMPKIN_SVG}</span>`;
    root.appendChild(patch);

    if (!animate) {
        return null;
    }

    let timer = 0;

    function launchBat() {
        if (!document.hidden) {
            const bat = document.createElement("span");
            bat.className = "season-bat";
            bat.innerHTML = BAT_SVG;
            bat.style.top = `${60 + Math.random() * 140}px`;
            bat.style.animationDuration = `${7 + Math.random() * 4}s`;
            if (Math.random() < 0.5) bat.classList.add("season-bat-reverse");
            bat.addEventListener("animationend", () => bat.remove(), { once: true });
            root.appendChild(bat);
        }

        timer = window.setTimeout(launchBat, 20000 + Math.random() * 20000);
    }

    // The first bat comes quickly so a preview shows one; then every 20-40s.
    timer = window.setTimeout(launchBat, 2500);

    return () => window.clearTimeout(timer);
}

const builders = {
    christmas: buildChristmas,
    newyear: buildNewYear,
    halloween: buildHalloween,
};
