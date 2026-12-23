// The kiosk's show player: brings scenes on screen with their transition, runs their videos,
// fetches the next scene's files ahead, and fits text to its slot. Blazor (KioskDisplay and
// SceneStage) renders the scenes into two stages; this only fills the empty video hosts it left,
// so Blazor and this never manage the same elements.
//
// The kiosk app bundles this file (and showPlayer.css) for its offline player, which builds the
// same elements as SceneStage itself (Lanyard.Client/ProjectionPrograms/Offline/Player/player.js).
// A change here reaches kiosks offline only with the next kiosk release, so keep what player.js
// calls (init, enter, clear) working for the kiosks already out there.
//
// Videos are owned here, per stage, and always paused and emptied before they're dropped: a
// detached <video> keeps playing its sound until it's garbage collected.

let root = null;
let dotnet = null;
let paused = false;
let latestSequence = 0;
let finishTimer = null;

// The stage animating out, while a transition runs.
let leaving = null;
let resizeObserver = null;

// stageId -> Map(hostId -> { video, url })
const stageVideos = new Map();

// url -> preloaded element, kept until used or replaced by the next scene's list.
const preloaded = new Map();

const report = (method, ...args) => dotnet?.invokeMethodAsync(method, ...args).catch(() => { });

// Clocks, countdowns and slideshows tick here, once a second, for every scene on the page (the
// kiosk's stages, the editor's preview and its thumbnails), so the server never re-renders for them.
const clockFormats = {
    time: new Intl.DateTimeFormat('en-GB', { timeZone: 'Europe/London', hour: '2-digit', minute: '2-digit', hour12: false }),
    seconds: new Intl.DateTimeFormat('en-GB', { timeZone: 'Europe/London', hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: false }),
    date: new Intl.DateTimeFormat('en-GB', { timeZone: 'Europe/London', weekday: 'short', day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit', hour12: false }),
};

function formatRemaining(ms) {
    const total = Math.ceil(ms / 1000);
    const hours = Math.floor(total / 3600);
    const minutes = Math.floor((total % 3600) / 60);
    const seconds = total % 60;
    const two = n => String(n).padStart(2, '0');
    return hours > 0 ? `${hours}:${two(minutes)}:${two(seconds)}` : `${minutes}:${two(seconds)}`;
}

// The venue's date (yyyy-MM-dd), for moving a countdown on to the next day's target.
const venueDate = new Intl.DateTimeFormat('en-CA', { timeZone: 'Europe/London', year: 'numeric', month: '2-digit', day: '2-digit' });

// Sets ticking text, refitting its box when the text's length changes (digits to words, say).
function setTicker(el, text) {
    if (el.textContent === text) {
        return;
    }

    const lengthChanged = el.textContent.length !== text.length;
    el.textContent = text;

    if (lengthChanged) {
        const box = el.closest('[data-fit="1"]');
        if (box) {
            fit(box);
        }
    }
}

function tick() {
    const now = Date.now();

    for (const el of document.querySelectorAll('[data-clock]')) {
        const format = clockFormats[el.dataset.clock] ?? clockFormats.time;
        setTicker(el, format.format(now));
    }

    const today = venueDate.format(now);

    for (const el of document.querySelectorAll('[data-countdown-to]')) {
        // Left on screen past midnight: count to the same time on the new day.
        if (el.dataset.countdownDay && el.dataset.countdownDay < today) {
            const days = Math.round((Date.parse(today) - Date.parse(el.dataset.countdownDay)) / 86400000);
            el.dataset.countdownTo = String(Number(el.dataset.countdownTo) + days * 86400000);
            el.dataset.countdownDay = today;
        }

        const remaining = Number(el.dataset.countdownTo) - now;
        setTicker(el, remaining > 0 ? formatRemaining(remaining) : (el.dataset.done ?? ''));
    }

    for (const show of document.querySelectorAll('.show-slideshow')) {
        const pictures = show.querySelectorAll('img');

        if (pictures.length < 2) {
            continue;
        }

        const every = Math.max(2, Number(show.dataset.seconds) || 6) * 1000;
        const next = Number(show.dataset.next ?? 0);

        if (!next) {
            show.dataset.next = String(now + every);
        } else if (now >= next) {
            const current = [...pictures].findIndex(p => p.classList.contains('is-current'));
            pictures[Math.max(0, current)].classList.remove('is-current');
            pictures[(current + 1) % pictures.length].classList.add('is-current');
            show.dataset.next = String(now + every);
        }
    }
}

setInterval(tick, 1000);

export function init(rootElement, dotnetRef) {
    root = rootElement;
    dotnet = dotnetRef;

    resizeObserver = new ResizeObserver(() => fitAll(root));
    resizeObserver.observe(root);
}

export function enter(plan) {
    if (!root) {
        return;
    }

    latestSequence = plan.sequence;
    paused = plan.paused;

    const stage = document.getElementById(plan.stageId);
    const previous = plan.previousStageId ? document.getElementById(plan.previousStageId) : null;

    if (!stage) {
        return;
    }

    // A scene that arrives before the last transition finished: the stage that was leaving goes now.
    finishLeaving(plan.stageId);

    // Blazor made this stage's elements fresh (unless it's a held copy or a repeat of the same
    // scene), so whatever this stage had before is gone from the page: stop it. A held copy keeps
    // the videos the plan says to keep and that are still in place; the rest start again.
    releaseStage(plan.stageId, plan.continueBackground ? keptHosts(plan.stageId, plan.videos) : null);

    for (const mount of plan.videos) {
        mountVideo(plan.stageId, mount, plan.sequence);
    }

    tick();
    fitAll(stage);
    runTransition(stage, previous, plan);
    preload(plan.preload);
}

// Nothing in the show can show right now: stop every video (Blazor empties the stages).
export function clear() {
    clearTimeout(finishTimer);
    leaving = null;

    for (const stageId of [...stageVideos.keys()]) {
        releaseStage(stageId, null);
    }
}

export function setPaused(isPaused) {
    paused = isPaused;

    for (const videos of stageVideos.values()) {
        for (const { video } of videos.values()) {
            if (isPaused) {
                video.pause();
            } else if (video.paused && !video.ended) {
                video.play().catch(() => { });
            }
        }
    }
}

// Fits the auto-sized text inside one element (the editor's scene thumbnails).
export function fitWithin(element, attempt = 0) {
    if (!element) {
        return;
    }

    // Inside a dialog that's still opening, the thumbnail itself measures nothing for a frame or
    // two: try again until it has a size.
    if (!element.clientHeight && attempt < 30) {
        requestAnimationFrame(() => fitWithin(element, attempt + 1));
        return;
    }

    tick();
    fitAll(element);
}

// Text changed (new live data): fit it again.
export function refit() {
    if (root) {
        fitAll(root);
    }
}

export function dispose() {
    clearTimeout(finishTimer);
    resizeObserver?.disconnect();

    for (const stageId of [...stageVideos.keys()]) {
        releaseStage(stageId, null);
    }

    for (const element of preloaded.values()) {
        emptyVideo(element);
    }

    preloaded.clear();
    root = null;
    dotnet = null;
}

// A video that failed or lost its source starts again rather than being carried on: a kept
// scene would otherwise stay blank until the show moved to another scene.
function isHealthy(video) {
    return !video.error && video.networkState !== HTMLMediaElement.NETWORK_NO_SOURCE;
}

// The hosts on a stage whose elements Blazor kept (a held copy) and whose video the plan keeps:
// their videos keep playing.
function keptHosts(stageId, mounts) {
    const kept = new Set();
    const videos = stageVideos.get(stageId);
    const keep = new Set(mounts.filter(m => m.keep).map(m => m.hostId));

    for (const hostId of videos?.keys() ?? []) {
        const host = document.getElementById(hostId);
        const entry = videos.get(hostId);

        if (keep.has(hostId) && host && entry && host.contains(entry.video) && isHealthy(entry.video)) {
            kept.add(hostId);
        }
    }

    return kept;
}

function releaseStage(stageId, keep) {
    const videos = stageVideos.get(stageId);

    if (!videos) {
        return;
    }

    for (const [hostId, entry] of [...videos]) {
        if (keep?.has(hostId)) {
            continue;
        }

        entry.watch?.abort();
        emptyVideo(entry.video);
        videos.delete(hostId);
    }
}

function emptyVideo(video) {
    try {
        video.pause();
        video.removeAttribute('src');
        video.load();
        video.remove();
    } catch {
        // Already gone.
    }
}

function mountVideo(stageId, mount, sequence) {
    const host = document.getElementById(mount.hostId);

    if (!host) {
        return;
    }

    // Already playing here (a held copy of the previous scene): it carries on, and only takes this
    // scene's settings and, if this scene moves on when it ends, a watcher for the new announcement.
    const existing = stageVideos.get(stageId)?.get(mount.hostId);

    if (mount.keep && existing && existing.url === mount.url && host.contains(existing.video) && isHealthy(existing.video)) {
        existing.watch?.abort();
        existing.watch = null;
        existing.video.loop = mount.loop;
        existing.video.volume = Math.min(1, Math.max(0, mount.volume));

        if (mount.reportsEnd) {
            existing.watch = watchEnd(existing.video, sequence);
        }

        return;
    }

    let video = preloaded.get(mount.url);
    preloaded.delete(mount.url);

    if (!video) {
        video = document.createElement('video');
        video.preload = 'auto';
        video.src = mount.url;
    }

    video.className = 'show-video';
    video.playsInline = true;
    video.autoplay = true;
    // Silent videos (the editor's preview) are muted rather than just turned down: browsers only
    // autoplay a muted video before someone has clicked the page.
    video.muted = mount.volume <= 0;
    video.loop = mount.loop;
    video.volume = Math.min(1, Math.max(0, mount.volume));
    video.style.objectFit = mount.fit;

    host.replaceChildren(video);

    const entry = { video, url: mount.url, watch: null };

    if (!stageVideos.has(stageId)) {
        stageVideos.set(stageId, new Map());
    }

    stageVideos.get(stageId).set(mount.hostId, entry);

    // A page that joined part-way through picks the video up where the scene is.
    if (mount.seekSeconds > 0.5) {
        const seek = () => {
            const length = video.duration;

            if (Number.isFinite(length) && length > 0) {
                video.currentTime = mount.loop ? mount.seekSeconds % length : Math.min(mount.seekSeconds, Math.max(0, length - 0.25));
            }
        };

        if (video.readyState >= 1) {
            seek();
        } else {
            video.addEventListener('loadedmetadata', seek, { once: true });
        }
    }

    if (mount.reportsEnd) {
        entry.watch = watchEnd(video, sequence);
    }

    if (paused) {
        video.pause();
    } else {
        video.play().catch(() => { });
    }
}

// Tells the server the video's length once known and when it ends (or fails, so the show moves
// on instead of waiting out the server's timeout).
function watchEnd(video, sequence) {
    const watch = new AbortController();
    const signal = watch.signal;

    // NaN/Infinity don't survive JSON; -1 tells the server the length isn't known.
    const reportLoaded = () => report('VideoLoaded', sequence, Number.isFinite(video.duration) ? video.duration : -1);

    video.addEventListener('loadedmetadata', reportLoaded, { signal });

    // Some files (recorded WebMs) only learn their length while playing: pass it on once known.
    video.addEventListener('durationchange', () => {
        if (video.readyState >= 1 && Number.isFinite(video.duration)) {
            reportLoaded();
        }
    }, { signal });
    video.addEventListener('ended', () => report('VideoEnded', sequence, false), { signal });
    video.addEventListener('error', () => report('VideoEnded', sequence, true), { signal });

    // The element may have got there before this ran (a preloaded video).
    if (video.error) {
        report('VideoEnded', sequence, true);
    } else if (video.ended) {
        report('VideoEnded', sequence, false);
    } else if (video.readyState >= 1) {
        reportLoaded();
    }

    return watch;
}

function runTransition(stage, previous, plan) {
    clearTimeout(finishTimer);

    const transition = previous ? plan.transition : 'cut';
    const ms = transition === 'cut' ? 0 : Math.max(0, plan.transitionMilliseconds);

    for (const element of [stage, previous]) {
        element?.classList.remove('show-enter', 'show-leave', 'show-t-fade', 'show-t-slide', 'show-t-zoom');
    }

    stage.style.setProperty('--show-transition', `${ms}ms`);
    stage.dataset.front = '1';
    leaving = previous && ms > 0 ? previous : null;

    if (previous) {
        previous.style.setProperty('--show-transition', `${ms}ms`);

        if (ms > 0) {
            // Restart the animations even if the same classes were on a moment ago.
            void stage.offsetWidth;
            stage.classList.add('show-enter', `show-t-${transition}`);
            previous.classList.add('show-leave', `show-t-${transition}`);
        } else {
            previous.dataset.front = '0';
        }
    }

    const sequence = plan.sequence;

    finishTimer = setTimeout(() => {
        if (sequence !== latestSequence) {
            return;
        }

        stage.classList.remove('show-enter', `show-t-${transition}`);

        if (previous) {
            previous.classList.remove('show-leave', `show-t-${transition}`);
            previous.dataset.front = '0';
            releaseStage(previous.id, null);
        }

        leaving = null;
        report('TransitionFinished', sequence);
    }, ms + 50);
}

// Ends a transition that a newer scene interrupted: the stage that was leaving is hidden and its
// videos stopped (Blazor drops its elements after the newer scene's transition), unless the newer
// scene is going onto that same stage.
function finishLeaving(enteringStageId) {
    if (!leaving) {
        return;
    }

    const stage = leaving;
    leaving = null;

    stage.classList.remove('show-leave', 'show-t-fade', 'show-t-slide', 'show-t-zoom');

    if (stage.id !== enteringStageId) {
        stage.dataset.front = '0';
        releaseStage(stage.id, null);
    }
}

function preload(files) {
    const wanted = new Set(files.map(f => f.url));

    // Only the next scene's files are kept ready: anything else fetched earlier is let go.
    for (const [url, element] of [...preloaded]) {
        if (!wanted.has(url)) {
            emptyVideo(element);
            preloaded.delete(url);
        }
    }

    for (const file of files) {
        if (file.kind === 'image') {
            const image = new Image();
            image.decoding = 'async';
            image.src = file.url;
        } else if (file.kind === 'video' && !preloaded.has(file.url) && !isPlaying(file.url)) {
            const video = document.createElement('video');
            video.preload = 'auto';
            video.muted = true;
            video.src = file.url;
            preloaded.set(file.url, video);
        }
    }
}

function isPlaying(url) {
    for (const videos of stageVideos.values()) {
        for (const entry of videos.values()) {
            if (entry.url === url) {
                return true;
            }
        }
    }

    return false;
}

// Auto-sized text grows to the largest size that fits its box, found by halving.
function fitAll(scope) {
    for (const box of scope.querySelectorAll('[data-fit="1"]')) {
        fit(box);
    }
}

function fit(box) {
    const inner = box.querySelector('.show-text-inner') ?? box;
    const height = box.clientHeight;
    const width = box.clientWidth;

    if (!height || !width) {
        return;
    }

    let low = 8;
    let high = Math.max(low, Math.floor(height * 0.9));

    while (low < high) {
        const middle = Math.ceil((low + high) / 2);
        inner.style.fontSize = `${middle}px`;

        if (inner.scrollHeight <= height && inner.scrollWidth <= width) {
            low = middle;
        } else {
            high = middle - 1;
        }
    }

    inner.style.fontSize = `${low}px`;
}
