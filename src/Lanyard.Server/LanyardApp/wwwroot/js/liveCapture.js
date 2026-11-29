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

    // Labels are hidden until the page has camera permission. Only open a default stream to
    // reveal them when they're missing: every extra open is another chance for a camera that's
    // slow to let go (or held elsewhere) to refuse.
    let devices = await navigator.mediaDevices.enumerateDevices();
    let primingStream = null;

    if (!devices.some(d => d.kind === "videoinput" && d.label)) {
        primingStream = await openWithRetry({ video: true, audio: false });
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

    if (videoDeviceId) {
        videoConstraints.deviceId = { exact: videoDeviceId };
    }

    // Always re-acquire: the priming stream used default constraints (typically 640x480).
    if (primingStream) {
        primingStream.getTracks().forEach(t => t.stop());
    }

    return await openWithRetry({
        video: videoConstraints,
        audio: audioConstraint
    });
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

        const scale = window.devicePixelRatio || 1;
        const targetWidth = Math.round((window.screen.width || 1920) * scale);
        const targetHeight = Math.round((window.screen.height || 1080) * scale);

        const stream = await acquireCaptureStream(deviceLabel, enableAudio, targetWidth, targetHeight);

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
