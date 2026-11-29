// Kiosk "Play a Video" step helpers: pausing with the program, and telling the server when a
// Wait Until Video Ends step's video has loaded and finished.

// Reports the video's length once known, and its end (or a load error, so the program moves on
// instead of waiting out the server's timeout). Safe to call again for the same element.
export function watchVideo(id, dotnetRef) {
    const video = document.getElementById(id);
    if (!video) {
        return;
    }

    video._lanyardWatch?.abort();
    const watch = new AbortController();
    video._lanyardWatch = watch;

    const report = (method, ...args) => dotnetRef.invokeMethodAsync(method, ...args).catch(() => { });

    // NaN/Infinity don't survive JSON; -1 tells the server the length isn't known.
    const reportLoaded = () => report('VideoLoaded', Number.isFinite(video.duration) ? video.duration : -1);

    video.addEventListener('loadedmetadata', reportLoaded, { signal: watch.signal });

    // Some files (recorded WebMs) only learn their length while playing: pass it on once known.
    video.addEventListener('durationchange', () => {
        if (video.readyState >= 1 && Number.isFinite(video.duration)) {
            reportLoaded();
        }
    }, { signal: watch.signal });
    video.addEventListener('ended', () => report('VideoEnded', false), { signal: watch.signal });
    video.addEventListener('error', () => report('VideoEnded', true), { signal: watch.signal });

    // The element may have got there before this ran.
    if (video.error) {
        report('VideoEnded', true);
    } else if (video.ended) {
        report('VideoEnded', false);
    } else if (video.readyState >= 1) {
        reportLoaded();
    }
}

export function unwatchVideo(id) {
    const video = document.getElementById(id);
    video?._lanyardWatch?.abort();
}

export function setVideoPaused(id, paused) {
    const video = document.getElementById(id);
    if (!video) {
        return;
    }

    if (paused) {
        video.pause();
    } else if (video.paused && !video.ended) {
        video.play().catch(() => { });
    }
}
