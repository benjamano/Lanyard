// Messages from OfflineProjectionRunner (via ProjectionWindow.PostOfflineMessage):
//   { type: "theme", dark: true }
//   { type: "scene", sequence: 3, scene: {...}, next: {...} | null, files: { "<file id>": "https://lanyard-media.local/<name>" } }
//   { type: "idle" }    nothing on this screen can play offline
// and, from a server older than shows:
//   { type: "text", text: "..." }
//   { type: "video", src: "https://lanyard-media.local/<id>.mp4", loop: false, volume: 60 }
//
// Scenes are drawn into the same elements the server's SceneStage renders, then brought on with
// the server's showPlayer.js, so transitions, text fitting, clocks, countdowns and slideshows all
// work as they do online. What the player reports (a video's length and end) goes back to the
// runner, which waits on it for "when the video ends" scenes.
import * as player from './showPlayer.js';

const shows = document.getElementById('shows');
const text = document.getElementById('text');
const video = document.getElementById('video');
const idle = document.getElementById('idle');

const slotCounts = { full: 1, split: 2, 'lower-third': 2, 'l-shape': 3, pip: 2, grid: 4 };

let front = null;
let currentScene = null;
let latestSequence = 0;

// Stands in for the Blazor component showPlayer.js reports to online.
const bridge = {
    invokeMethodAsync(method, sequence, value) {
        if (method === 'TransitionFinished') {
            // The stage that went out has finished leaving: empty it, as Blazor does online.
            if (sequence === latestSequence && front !== null) {
                document.getElementById(`show-stage-${1 - front}`).replaceChildren();
            }
        } else {
            window.chrome?.webview?.postMessage({ type: method, sequence, value: typeof value === 'number' ? value : 0 });
        }

        return Promise.resolve();
    },
};

player.init(shows, bridge);

function show(element) {
    for (const el of [shows, text, video, idle]) {
        el.hidden = el !== element;
    }

    if (element !== video) {
        video.pause();
        video.removeAttribute('src');
        video.load();
    }

    if (element !== shows && front !== null) {
        player.clear();
        for (const stage of shows.querySelectorAll('.show-stage')) {
            stage.replaceChildren();
            stage.dataset.front = '0';
        }
        front = null;
        currentScene = null;
    }
}

function el(tag, className, attributes) {
    const element = document.createElement(tag);

    if (className) {
        element.className = className;
    }

    for (const [name, value] of Object.entries(attributes ?? {})) {
        if (value !== null && value !== undefined) {
            element.setAttribute(name, value);
        }
    }

    return element;
}

function fitted(className, value, extraClass, extraAttributes) {
    const box = el('div', className, { 'data-fit': '1' });
    const inner = el('span', `show-text-inner${extraClass ? ' ' + extraClass : ''}`, extraAttributes);
    inner.textContent = value ?? '';
    box.append(inner);
    return box;
}

// Only a #rrggbb ever comes from the server, but it goes into a style, so it's checked again.
const isColour = value => typeof value === 'string' && /^#[0-9a-fA-F]{6}$/.test(value);

function coloured(element, colour) {
    if (isColour(colour)) {
        element.style.color = colour;
    }

    return element;
}

const venueDay = new Intl.DateTimeFormat('en-CA', { timeZone: 'Europe/London', year: 'numeric', month: '2-digit', day: '2-digit' });
const venueParts = new Intl.DateTimeFormat('en-GB', { timeZone: 'Europe/London', hourCycle: 'h23', year: 'numeric', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', second: '2-digit' });

// How far the venue's clock is ahead of UTC at a moment.
function venueOffset(at) {
    const parts = Object.fromEntries(venueParts.formatToParts(at).map(p => [p.type, p.value]));
    const asUtc = Date.UTC(Number(parts.year), Number(parts.month) - 1, Number(parts.day), Number(parts.hour) % 24, Number(parts.minute), Number(parts.second));
    return asUtc - Math.floor(at / 1000) * 1000;
}

// Today's (venue time) hh:mm as a moment, and today's date, for showPlayer's countdown ticker.
function todayAt(hhmm) {
    const day = venueDay.format(Date.now());
    const [year, month, date] = day.split('-').map(Number);
    const [hours, minutes] = (hhmm ?? '12:00').split(':').map(Number);
    const wall = Date.UTC(year, month - 1, date, hours || 0, minutes || 0);
    // The offset at the target itself (found in two passes, so a target near the clocks changing
    // gets that day's offset). A time skipped when the clocks go forward lands an hour later.
    const guess = wall - venueOffset(wall);
    return { at: wall - venueOffset(guess), day };
}

function layerContent(layer, stage, files) {
    const align = `show-align-${layer.align ?? 'centre'}`;

    switch (layer.kind) {
        case 'text': {
            const auto = (layer.size ?? 'auto') === 'auto';
            const box = coloured(el('div', `show-text show-text-${layer.size ?? 'auto'} ${align}`, { 'data-fit': auto ? '1' : null }), layer.colour);
            const inner = el('span', 'show-text-inner');
            inner.textContent = layer.text ?? '';
            box.append(inner);
            return box;
        }

        case 'title': {
            const box = coloured(el('div', `show-title ${align}`), layer.colour);
            box.append(fitted('show-title-main', layer.text));
            if (layer.subtitle) {
                box.append(fitted('show-title-sub', layer.subtitle));
            }
            return box;
        }

        case 'clock': {
            const box = coloured(el('div', `show-title ${align}`), layer.colour);
            if (layer.text) {
                box.append(fitted('show-title-sub', layer.text));
            }
            box.append(fitted('show-title-main', '', 'show-ticker', { 'data-clock': layer.clockFormat ?? 'time' }));
            return box;
        }

        case 'countdown': {
            const box = coloured(el('div', `show-title ${align}`), layer.colour);
            const target = todayAt(layer.countdownTarget);
            if (layer.text) {
                box.append(fitted('show-title-sub', layer.text));
            }
            box.append(fitted('show-title-main', '', 'show-ticker', {
                'data-countdown-to': String(target.at),
                'data-countdown-day': target.day,
                'data-done': layer.doneText ?? '',
            }));
            return box;
        }

        case 'qr': {
            const box = el('div', 'show-qr');
            if (layer.image?.startsWith('data:image/png;base64,')) {
                box.append(el('img', 'show-qr-code', { src: layer.image, alt: 'QR code' }));
            }
            if (layer.text) {
                box.append(fitted('show-qr-caption', layer.text));
            }
            return box;
        }

        case 'image': {
            const url = files[layer.fileIds?.[0]];
            return url ? el('img', `show-image show-fit-${layer.fit ?? 'cover'}`, { src: url, alt: '' }) : null;
        }

        case 'slideshow': {
            const box = el('div', 'show-slideshow', { 'data-seconds': String(layer.secondsEach || 6) });
            const urls = (layer.fileIds ?? []).map(id => files[id]).filter(Boolean);
            urls.forEach((url, i) => box.append(el('img', `show-image show-fit-${layer.fit ?? 'cover'}${i === 0 ? ' is-current' : ''}`, { src: url, alt: '' })));
            return box;
        }

        case 'video':
            return el('div', 'show-video-host', { id: `show-layer-${stage}-${layer.slot}` });

        default:
            return null;
    }
}

// The scene's elements, as SceneStage renders them. A scene that carries on the background video
// keeps the element it's playing in.
function draw(scene, stage, files, keepBackground) {
    const container = document.getElementById(`show-stage-${stage}`);
    const kept = keepBackground ? container.querySelector('.show-bg-video') : null;

    const root = el('div', `show-scene show-layout-${scene.layout ?? 'full'}${scene.hasBackground ? ' show-has-bg' : ''}`);

    if (scene.hasBackground && isColour(scene.backgroundColour)) {
        root.style.backgroundColor = scene.backgroundColour;
    }

    if (scene.backgroundImageId && files[scene.backgroundImageId]) {
        root.append(el('img', 'show-bg-image', { src: files[scene.backgroundImageId], alt: '' }));
    } else if (scene.backgroundVideoId) {
        root.append(kept ?? el('div', 'show-bg-video', { id: `show-bg-${stage}` }));
    }

    const slots = slotCounts[scene.layout] ?? 1;

    for (let slot = 0; slot < slots; slot++) {
        const box = el('div', `show-slot show-slot-${slot}`);
        const layer = (scene.layers ?? []).find(l => l.slot === slot);
        const content = layer ? layerContent(layer, stage, files) : null;

        if (content) {
            box.append(content);
        }

        root.append(box);
    }

    container.replaceChildren(root);
}

function videosOf(scene, stage, files, keepBackground) {
    const videos = [];

    if (scene.backgroundVideoId && files[scene.backgroundVideoId]) {
        videos.push({
            hostId: `show-bg-${stage}`,
            url: files[scene.backgroundVideoId],
            volume: (scene.backgroundVolume ?? 0) / 100,
            loop: !!scene.backgroundLoop,
            fit: 'cover',
            reportsEnd: !!scene.backgroundReportsEnd,
            seekSeconds: 0,
            keep: keepBackground,
        });
    }

    for (const layer of scene.layers ?? []) {
        const url = layer.kind === 'video' ? files[layer.fileIds?.[0]] : null;

        if (url) {
            videos.push({
                hostId: `show-layer-${stage}-${layer.slot}`,
                url,
                volume: (layer.volume ?? 0) / 100,
                loop: !!layer.loop,
                fit: layer.fit ?? 'cover',
                reportsEnd: !!layer.reportsEnd,
                seekSeconds: 0,
                keep: false,
            });
        }
    }

    return videos;
}

function preloadOf(scene, files) {
    if (!scene) {
        return [];
    }

    const list = [];
    const add = (id, kind) => files[id] && list.push({ url: files[id], kind });

    add(scene.backgroundImageId, 'image');
    add(scene.backgroundVideoId, 'video');

    for (const layer of scene.layers ?? []) {
        for (const id of layer.fileIds ?? []) {
            add(id, layer.kind === 'video' ? 'video' : 'image');
        }
    }

    return list;
}

function playScene(message) {
    const scene = message.scene;
    const files = message.files ?? {};

    // The page reloaded and was sent the scene it already shows: leave it be.
    if (message.sequence === latestSequence && currentScene) {
        return;
    }

    show(shows);

    const continues = front !== null && !!scene.continueBackground && currentScene?.backgroundVideoId === scene.backgroundVideoId;
    const target = front === null || continues ? (front ?? 0) : 1 - front;
    const previous = front === null || continues ? null : front;

    draw(scene, target, files, continues);

    latestSequence = message.sequence;
    front = target;
    currentScene = scene;

    player.enter({
        stageId: `show-stage-${target}`,
        previousStageId: previous === null ? null : `show-stage-${previous}`,
        sequence: message.sequence,
        transition: continues ? 'cut' : (scene.transition ?? 'cut'),
        transitionMilliseconds: scene.transitionMilliseconds ?? 0,
        continueBackground: continues,
        paused: false,
        videos: videosOf(scene, target, files, continues),
        preload: preloadOf(message.next, files),
    });
}

function handle(message) {
    switch (message.type) {
        case 'theme':
            document.body.className = message.dark ? 'dark' : 'light';
            break;

        case 'scene':
            playScene(message);
            break;

        case 'text':
            text.textContent = message.text ?? '';
            show(text);
            break;

        case 'video':
            // Same video on consecutive steps keeps playing rather than restarting, like the
            // online page.
            if (video.getAttribute('src') !== message.src) {
                video.src = message.src;
            }
            video.loop = !!message.loop;
            video.volume = Math.min(Math.max((message.volume ?? 100) / 100, 0), 1);
            show(video);
            video.play().catch(() => { /* autoplay is allowed by the kiosk's browser flags */ });
            break;

        case 'idle':
            show(idle);
            break;
    }
}

window.chrome?.webview?.addEventListener('message', event => handle(event.data));
