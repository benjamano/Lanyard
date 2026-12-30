// liveCapture.js
// Camera capture and video volume for the kiosk's Play Video and Live Capture templates. A module
// imported by those templates (and by video-stream.js, which shares acquireCaptureStream), so it
// only loads on kiosks rather than on every page from App.razor.

export function setVideoVolume(id, volume) {
    const video = document.getElementById(id);
    if (video) {
        video.volume = volume;
    }
}

const liveCaptureStreams = {};
// Goes up each time a video element's camera is started or stopped, so a camera that opens late can
// tell it's no longer wanted.
const liveCaptureStarts = {};

// Acquires a MediaStream for the capture device whose label best matches deviceLabel
// (exact match first, then contains; empty label = default camera). Throws on failure.
// Shared by the local kiosk capture (startLiveCapture) and the WebRTC publisher
// (video-stream.js).
// nativeShape: take the camera's own nearest mode, with no cropping or reshaping to the target's
// shape. The video publisher uses it because its one open is shared by screens of every shape.
export async function acquireCaptureStream(deviceLabel, enableAudio, targetWidth, targetHeight, nativeShape = false) {
    if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia) {
        throw new Error("Camera API unavailable. The page must be served from a secure origin (https or localhost).");
    }

    // The ideal capture size steers the browser's constraint matching toward the camera
    // mode closest to the display (e.g. 16:9 1080p over the 4:3 default), or the largest
    // available mode when the target outresolves the camera.
    // nativeShape: among the camera's own modes (resizeMode "none", so nothing is cropped),
    // prefer the target's shape and 30fps as well as its size. Width and height alone let a
    // capture card listing both "1080p 16:9" and "1200p 4:3" (1600x1200) be opened in the 4:3
    // one, squashing a 16:9 HDMI picture. A camera with only 4:3 modes still opens in 4:3.
    const videoConstraints = nativeShape
        ? {
            width: { ideal: targetWidth },
            height: { ideal: targetHeight },
            aspectRatio: { ideal: targetWidth / targetHeight },
            frameRate: { ideal: 30 },
            resizeMode: "none"
        }
        : {
            width: { ideal: targetWidth },
            height: { ideal: targetHeight },
            aspectRatio: { ideal: targetWidth / targetHeight }
        };

    // Labels are hidden until the page has camera permission, so with none yet the camera has
    // to be opened once to find the device by name. That open asks for the same size and shape
    // as the real one, and is kept when it turned out to be the right camera: a capture card
    // opened at the browser's default 640x480 and closed again kept sending 640x480 to the
    // re-open straight after it, until something else (the Windows Camera app) reset it.
    let devices = await navigator.mediaDevices.enumerateDevices();
    let primingStream = null;

    if (!devices.some(d => d.kind === "videoinput" && d.label)) {
        primingStream = await openWithRetry({ video: { ...videoConstraints }, audio: false });
        devices = await navigator.mediaDevices.enumerateDevices();
    }

    const label = (deviceLabel || "").trim().toLowerCase();

    let videoDeviceId = null;
    if (label) {
        const videoInputs = devices.filter(d => d.kind === "videoinput");
        const match = videoInputs.find(d => d.label.toLowerCase() === label)
            || videoInputs.find(d => d.label.toLowerCase().includes(label));
        if (match) {
            videoDeviceId = match.deviceId;
        }
    }

    let audioConstraint = false;
    if (enableAudio) {
        const audioInputs = devices.filter(d => d.kind === "audioinput");
        const audioMatch = label ? audioInputs.find(d => d.label.toLowerCase().includes(label)) : null;
        audioConstraint = audioMatch ? { deviceId: { exact: audioMatch.deviceId } } : true;
    }

    if (primingStream) {
        const primedTrack = primingStream.getVideoTracks()[0];
        const primedDeviceId = primedTrack && primedTrack.getSettings ? primedTrack.getSettings().deviceId : null;

        // The default camera was the one wanted (or no particular one was): keep it open.
        if (primedTrack && (!videoDeviceId || primedDeviceId === videoDeviceId)) {
            if (nativeShape) {
                await insistOnMode(primedTrack, targetWidth, targetHeight);
            }

            if (!audioConstraint) {
                return primingStream;
            }

            try {
                const audioStream = await openWithRetry({ video: false, audio: audioConstraint });
                return new MediaStream([primedTrack, ...audioStream.getAudioTracks()]);
            } catch (e) {
                primingStream.getTracks().forEach(t => t.stop());
                throw e;
            }
        }

        // A different camera: close it before opening the one wanted.
        primingStream.getTracks().forEach(t => t.stop());
    }

    if (videoDeviceId) {
        videoConstraints.deviceId = { exact: videoDeviceId };
    }

    const stream = await openWithRetry({
        video: videoConstraints,
        audio: audioConstraint
    });

    if (nativeShape && stream.getVideoTracks()[0]) {
        await insistOnMode(stream.getVideoTracks()[0], targetWidth, targetHeight);
    }

    return stream;
}

// A capture card can come up in a smaller mode than asked for even though it has the one wanted
// (kiosk 557dfffd's MS2109 card opened at 640x480 after every reboot, though it lists 1080p,
// until the Windows Camera app had used it). Asking the open track for the exact mode makes the
// browser set it on the device. Only when the camera can do the target size; never throws.
async function insistOnMode(track, targetWidth, targetHeight) {
    try {
        const settings = track.getSettings ? track.getSettings() : {};
        const caps = track.getCapabilities ? track.getCapabilities() : {};
        if (!settings.width || !caps.width || !caps.height) return;

        const width = Math.min(targetWidth, caps.width.max);
        const height = Math.min(targetHeight, caps.height.max);
        if (settings.width >= width && settings.height >= height) return;

        await track.applyConstraints({
            width: { exact: width },
            height: { exact: height },
            frameRate: { ideal: 30 },
            resizeMode: "none"
        });
    } catch {
        // No such mode, or the camera refused: keep what it gave.
    }
}

// getUserMedia, retried a few times when the camera won't start: Windows can take a moment to
// release a camera that was just closed. Still failing after that usually means a capture card
// with no picture coming in (its source is switched off), or another program holding it,
// so say that rather than the browser's
// "Could not start video source".
async function openWithRetry(constraints) {
    const delaysMs = [500, 1000, 2000];

    for (let attempt = 0; ; attempt++) {
        try {
            return await navigator.mediaDevices.getUserMedia(constraints);
        } catch (e) {
            const busy = e && (e.name === "NotReadableError" || e.name === "TrackStartError");
            // AbortError is the browser giving up after its own start timeout, so retrying it
            // would stack several of those and outlast the viewer's wait. Report it at once.
            const timedOut = e && e.name === "AbortError";

            if (busy && attempt < delaysMs.length) {
                await new Promise(resolve => setTimeout(resolve, delaysMs[attempt]));
                continue;
            }

            if (busy || timedOut) {
                throw new Error("The kiosk couldn't start the camera. If it's a capture card, check the device plugged into it is switched on and sending a picture. Otherwise another app on the kiosk may be using it.");
            }

            if (e && (e.name === "NotFoundError" || e.name === "OverconstrainedError")) {
                throw new Error("The kiosk couldn't find the camera. Check it's plugged in.");
            }

            if (e && e.name === "NotAllowedError") {
                throw new Error("The kiosk's browser wasn't allowed to use the camera. Check the camera privacy settings in Windows.");
            }

            throw e;
        }
    }
}

export async function startLiveCapture(videoElementId, deviceLabel, enableAudio) {
    try {
        stopLiveCapture(videoElementId);
        const start = liveCaptureStarts[videoElementId];

        const scale = window.devicePixelRatio || 1;
        const targetWidth = Math.round((window.screen.width || 1920) * scale);
        const targetHeight = Math.round((window.screen.height || 1080) * scale);

        const stream = await acquireCaptureStream(deviceLabel, enableAudio, targetWidth, targetHeight);

        if (liveCaptureStarts[videoElementId] !== start) {
            stream.getTracks().forEach(t => t.stop());
            return "";
        }

        const video = document.getElementById(videoElementId);
        if (!video) {
            stream.getTracks().forEach(t => t.stop());
            return "Video element not found.";
        }

        liveCaptureStreams[videoElementId] = stream;
        video.srcObject = stream;
        video.muted = !enableAudio;

        try {
            await video.play();
        } catch {
            // Autoplay with sound can be blocked; retry muted so at least video shows.
            video.muted = true;
            await video.play().catch(() => { });
        }

        return "";
    } catch (e) {
        return e && e.message ? e.message : "Failed to start video capture.";
    }
}

export function stopLiveCapture(videoElementId) {
    liveCaptureStarts[videoElementId] = (liveCaptureStarts[videoElementId] || 0) + 1;

    try {
        const stream = liveCaptureStreams[videoElementId];
        if (stream) {
            stream.getTracks().forEach(t => t.stop());
            delete liveCaptureStreams[videoElementId];
        }

        const video = document.getElementById(videoElementId);
        if (video) {
            video.srcObject = null;
        }
    } catch {
        // Cleanup must never throw.
    }
}
