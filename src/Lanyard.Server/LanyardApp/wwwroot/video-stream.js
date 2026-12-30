// WebRTC plumbing for cross-client video streaming.
// videoPublisher runs on the hidden publisher page of the video source machine;
// videoViewer runs on the kiosk that displays the remote stream. SDP/ICE signaling
// travels through the server's VideoStreamSignalingService via Blazor circuits.
//
// A module, imported by VideoPublisher.razor, KioskLiveCaptureTemplate.razor and LiveCameraView.razor
// (the only components that stream video) rather than loaded on every page from App.razor.

import { acquireCaptureStream } from './js/liveCapture.js';

// STUN fallback used when the server supplies no ICE servers. Note it needs internet
// access; on an isolated LAN it is harmless (host candidates are still gathered) but a
// configured TURN server is what makes blocked networks work.
const DEFAULT_ICE_SERVERS = [{ urls: 'stun:stun.l.google.com:19302' }];

// Bits per second; see startSession.
const VIDEO_MAX_BITRATE = 8_000_000;

// How long a viewer's connection may take to get through. The browser doesn't always call one failed:
// with no address to try at the other end, it waits for ever.
const CONNECT_TIMEOUT_MS = 15000;

// The size the publisher always aims to open a camera at (the camera's nearest own mode). One open is shared by every viewer, so it
// can't follow whichever viewer asked first: a 4:3 projector would put a capture card into a 4:3
// mode and squash a 16:9 HDMI picture for everyone. Each viewer gets a scaled-down copy instead.
const CAPTURE_WIDTH = 1920;
const CAPTURE_HEIGHT = 1080;

function parseIceServers(iceServersJson) {
    try {
        const parsed = JSON.parse(iceServersJson || '[]');
        if (Array.isArray(parsed) && parsed.length > 0) {
            return parsed;
        }
    } catch {
        // fall through to default
    }
    return DEFAULT_ICE_SERVERS;
}

// Routes ICE candidate + connection-state events back to the server log (via the page's
// Blazor circuit) so a two-machine setup can be diagnosed from one console: which candidate
// types/IPs each side gathered, and exactly where the connection stalls.
function attachIceDiagnostics(pc, report) {
    pc.addEventListener('icegatheringstatechange', () => report('ice-gathering', pc.iceGatheringState));
    pc.addEventListener('iceconnectionstatechange', () => report('ice-connection', pc.iceConnectionState));
    pc.addEventListener('connectionstatechange', () => report('connection', pc.connectionState));
    pc.addEventListener('icecandidateerror', e => report('ice-candidate-error', `code=${e.errorCode} ${e.errorText || ''} url=${e.url || ''}`));
}

export const videoPublisher = (() => {
    let dotNetRef = null;
    const sessions = new Map(); // sessionId -> { pc, deviceKey, pendingCandidates, remoteDescSet }
    const opening = new Set();  // sessionIds still waiting for their camera to open
    const streams = new Map();  // deviceKey -> { opening, stream, refCount } — one camera open shared by N viewers

    // Returns { stream, deviceKey } - the key actually held, which endSession must release.
    async function acquireShared(deviceName, enableAudio) {
        const name = (deviceName || "").toLowerCase();
        const deviceKey = `${name}|${!!enableAudio}`;

        // A video-only viewer (e.g. the Clients page Live camera preview) can ride on a stream
        // that already carries audio: opening the same camera twice fails on many Windows
        // drivers, or takes it away from the kiosk already showing it. The viewer stays muted.
        const candidates = enableAudio ? [deviceKey] : [deviceKey, `${name}|true`];
        for (const key of candidates) {
            const existing = streams.get(key);
            if (existing) {
                existing.refCount++;
                try {
                    return { stream: await existing.opening, deviceKey: key };
                } catch (e) {
                    // It may only have been the sound that wouldn't open.
                    if (key !== deviceKey) return acquireShared(deviceName, enableAudio);
                    throw e;
                }
            }
        }

        // The camera's own mode nearest 1080p, not cropped or reshaped: a 4:3 webcam stays 4:3.
        // Listed before it's open, so a viewer that asks meanwhile waits for this one.
        const entry = { stream: null, refCount: 1 };
        entry.opening = acquireCaptureStream(deviceName, enableAudio, CAPTURE_WIDTH, CAPTURE_HEIGHT, true)
            .then(stream => entry.stream = stream);
        streams.set(deviceKey, entry);

        try {
            return { stream: await entry.opening, deviceKey: deviceKey };
        } catch (e) {
            streams.delete(deviceKey);
            throw e;
        }
    }

    // How far to shrink the shared camera picture so it fits inside the size this viewer asked
    // for (its screen, or a 720p tile), keeping the picture's shape. Never enlarges. Saves the
    // kiosk encoding full 1080p for a dashboard tile.
    function downscaleToFit(track, idealWidth, idealHeight) {
        const settings = track.getSettings ? track.getSettings() : {};
        if (!settings.width || !settings.height || !idealWidth || !idealHeight) return 1;
        return Math.max(1, settings.width / idealWidth, settings.height / idealHeight);
    }

    // The size of the first frame the track actually delivers, or why it couldn't be read.
    // Reads a clone so the shared track is never touched. Never throws. Returns how to give up: a
    // camera that sends nothing would otherwise be kept open by the clone.
    function reportFirstFrameSize(track, done) {
        if (typeof MediaStreamTrackProcessor === 'undefined') {
            done('unknown (no MediaStreamTrackProcessor)');
            return () => { };
        }

        const clone = track.clone();
        (async () => {
            try {
                const reader = new MediaStreamTrackProcessor({ track: clone }).readable.getReader();
                const { value: frame } = await reader.read();
                if (frame) {
                    done(`${frame.displayWidth}x${frame.displayHeight} (coded ${frame.codedWidth}x${frame.codedHeight})`);
                    frame.close();
                } else {
                    done('none');
                }
                reader.cancel().catch(() => { });
            } catch (e) {
                done(`unreadable (${e && e.message ? e.message : e})`);
            } finally {
                clone.stop();
            }
        })();

        return () => clone.stop();
    }

    function releaseShared(deviceKey) {
        const entry = streams.get(deviceKey);
        if (!entry) return;
        entry.refCount--;
        if (entry.refCount <= 0) {
            entry.stream.getTracks().forEach(t => t.stop());
            streams.delete(deviceKey);
        }
    }

    function endSession(sessionId) {
        opening.delete(sessionId);
        const session = sessions.get(sessionId);
        if (!session) return;
        sessions.delete(sessionId);
        try { session.pc.close(); } catch { }
        session.stopReadingFrame?.();
        releaseShared(session.deviceKey);
    }

    return {
        init(ref) {
            dotNetRef = ref;
        },

        async startSession(sessionId, deviceName, enableAudio, idealWidth, idealHeight, iceServersJson) {
            const report = (phase, detail) => {
                if (dotNetRef) dotNetRef.invokeMethodAsync('OnIceDiagnostic', sessionId, phase, detail);
            };

            opening.add(sessionId);

            try {
                const { stream, deviceKey } = await acquireShared(deviceName, enableAudio);

                // Ended before its camera had opened, so there's nobody to show it to.
                if (!opening.delete(sessionId)) {
                    releaseShared(deviceKey);
                    return;
                }

                const pc = new RTCPeerConnection({ iceServers: parseIceServers(iceServersJson) });
                sessions.set(sessionId, { pc: pc, deviceKey: deviceKey, pendingCandidates: [], remoteDescSet: false });

                attachIceDiagnostics(pc, report);

                // What the camera actually gave us, and what it can do: the picture's size and
                // shape are decided by the camera's mode, so this is the first thing to check
                // when a picture looks squashed or soft.
                const video = stream.getVideoTracks()[0];
                if (video) {
                    const st = video.getSettings ? video.getSettings() : {};
                    const caps = video.getCapabilities ? video.getCapabilities() : {};
                    report('capture', `opened ${st.width}x${st.height} (aspect ${st.aspectRatio ? st.aspectRatio.toFixed(2) : '?'}) @ ${st.frameRate}fps resize=${st.resizeMode}`
                        + ` (camera: width ${caps.width ? caps.width.min + '-' + caps.width.max : '?'},`
                        + ` height ${caps.height ? caps.height.min + '-' + caps.height.max : '?'},`
                        + ` aspect ${caps.aspectRatio ? caps.aspectRatio.min.toFixed(2) + '-' + caps.aspectRatio.max.toFixed(2) : '?'},`
                        + ` label '${video.label}'); viewer asked ${idealWidth}x${idealHeight}`);

                    // The mode Chrome asked for isn't always what arrives: a card whose mode another
                    // program set (or its power-on default) can keep sending that. Report the size
                    // of a real frame too.
                    sessions.get(sessionId).stopReadingFrame = reportFirstFrameSize(video, size => report('capture-frames', `first frame ${size}`));
                }

                // A shared stream may carry audio this viewer didn't ask for; don't send it.
                // Video gets a higher bitrate cap than the browser's default (about 2.5 Mbps),
                // which looked soft on a projector: a kiosk now shows its own camera through
                // this too. Congestion control still lowers it on a slow link.
                stream.getTracks()
                    .filter(t => enableAudio || t.kind === 'video')
                    .forEach(t => {
                        if (t.kind === 'video') {
                            const transceiver = pc.addTransceiver(t, {
                                direction: 'sendonly',
                                streams: [stream],
                                sendEncodings: [{
                                    maxBitrate: VIDEO_MAX_BITRATE,
                                    scaleResolutionDownBy: downscaleToFit(t, idealWidth, idealHeight)
                                }]
                            });
                            // WebRTC starts from a low bandwidth guess and by default drops the
                            // resolution while it ramps up (320x180 for the first few seconds on a
                            // LAN). Keep the camera's resolution and give up frame rate instead:
                            // a soft picture on a projector looks broken, a slightly jerky one
                            // for a moment doesn't.
                            try {
                                const params = transceiver.sender.getParameters();
                                params.degradationPreference = 'maintain-resolution';
                                transceiver.sender.setParameters(params).catch(() => { });
                            } catch {
                                // Not supported: fall back to the browser's default.
                            }
                        } else {
                            pc.addTrack(t, stream);
                        }
                    });

                pc.onicecandidate = e => {
                    if (e.candidate && dotNetRef) {
                        report('local-candidate', e.candidate.candidate);
                        dotNetRef.invokeMethodAsync('OnPublisherIceCandidate', sessionId, JSON.stringify(e.candidate));
                    }
                };

                pc.onconnectionstatechange = () => {
                    if (pc.connectionState === 'failed' && sessions.has(sessionId)) {
                        endSession(sessionId);
                        if (dotNetRef) {
                            dotNetRef.invokeMethodAsync('OnPublisherSessionError', sessionId, 'The WebRTC connection failed.');
                        }
                    }
                };

                const offer = await pc.createOffer();
                await pc.setLocalDescription(offer);

                if (dotNetRef) {
                    await dotNetRef.invokeMethodAsync('OnPublisherOffer', sessionId, offer.sdp);
                }
            } catch (e) {
                endSession(sessionId);
                if (dotNetRef) {
                    await dotNetRef.invokeMethodAsync('OnPublisherSessionError', sessionId,
                        e && e.message ? e.message : 'Failed to start video capture.');
                }
            }
        },

        async receiveAnswer(sessionId, sdpAnswer) {
            const session = sessions.get(sessionId);
            if (!session) return;

            await session.pc.setRemoteDescription({ type: 'answer', sdp: sdpAnswer });
            session.remoteDescSet = true;

            for (const candidate of session.pendingCandidates) {
                await session.pc.addIceCandidate(candidate).catch(() => { });
            }
            session.pendingCandidates = [];
        },

        async addIceCandidate(sessionId, candidateJson) {
            const session = sessions.get(sessionId);
            if (!session) return;

            const candidate = JSON.parse(candidateJson);
            if (dotNetRef && candidate && candidate.candidate) {
                dotNetRef.invokeMethodAsync('OnIceDiagnostic', sessionId, 'remote-candidate', candidate.candidate);
            }

            // ICE candidates can trickle in before the answer sets the remote description.
            if (session.remoteDescSet) {
                await session.pc.addIceCandidate(candidate).catch(() => { });
            } else {
                session.pendingCandidates.push(candidate);
            }
        },

        endSession(sessionId) {
            endSession(sessionId);
        },

        disposeAll() {
            opening.clear();
            for (const sessionId of Array.from(sessions.keys())) {
                endSession(sessionId);
            }
        },

        activeSessionCount() {
            return sessions.size;
        }
    };
})();

export const videoViewer = (() => {
    const sessions = new Map();        // sessionId -> { pc, videoElementId, pendingCandidates, remoteDescSet }
    const earlyCandidates = new Map(); // sessionId -> [candidate] arriving before receiveOffer runs

    return {
        getTargetDimensions() {
            const scale = window.devicePixelRatio || 1;
            return [
                Math.round((window.screen.width || 1920) * scale),
                Math.round((window.screen.height || 1080) * scale)
            ];
        },

        async receiveOffer(videoElementId, sessionId, sdpOffer, enableAudio, dotNetRef, iceServersJson) {
            const report = (phase, detail) => dotNetRef.invokeMethodAsync('OnIceDiagnostic', sessionId, phase, detail);

            const pc = new RTCPeerConnection({ iceServers: parseIceServers(iceServersJson) });
            const session = { pc: pc, videoElementId: videoElementId, pendingCandidates: [], remoteDescSet: false, connectedNotified: false, lostNotified: false, connectTimer: null, disconnectTimer: null };
            sessions.set(sessionId, session);

            attachIceDiagnostics(pc, report);

            pc.onicecandidate = e => {
                if (e.candidate) {
                    report('local-candidate', e.candidate.candidate);
                    dotNetRef.invokeMethodAsync('OnViewerIceCandidate', sessionId, JSON.stringify(e.candidate));
                }
            };

            // The publisher can die without its Blazor circuit disposing for minutes; the
            // peer connection state is the fast, authoritative death signal.
            const notifyLost = () => {
                if (session.lostNotified || !sessions.has(sessionId)) return;
                session.lostNotified = true;
                dotNetRef.invokeMethodAsync('OnViewerConnectionLost', sessionId);
            };

            session.connectTimer = setTimeout(notifyLost, CONNECT_TIMEOUT_MS);

            pc.onconnectionstatechange = () => {
                if (pc.connectionState === 'failed') {
                    notifyLost();
                } else if (pc.connectionState === 'disconnected') {
                    // 'disconnected' can be transient; only treat as lost if it persists.
                    if (!session.disconnectTimer) {
                        session.disconnectTimer = setTimeout(() => {
                            session.disconnectTimer = null;
                            if (pc.connectionState === 'disconnected' || pc.connectionState === 'failed') {
                                notifyLost();
                            }
                        }, 5000);
                    }
                } else if (pc.connectionState === 'connected') {
                    clearTimeout(session.connectTimer);

                    if (session.disconnectTimer) {
                        clearTimeout(session.disconnectTimer);
                        session.disconnectTimer = null;
                    }

                    // Until now the element is black: an answered offer only means both ends want
                    // a connection, not that the network allows one.
                    if (!session.connectedNotified && sessions.has(sessionId)) {
                        session.connectedNotified = true;
                        dotNetRef.invokeMethodAsync('OnViewerConnected', sessionId);
                    }
                }
            };

            pc.ontrack = async e => {
                // A session stopped while its tracks were arriving must not take over the element.
                if (!sessions.has(sessionId)) return;

                const video = document.getElementById(videoElementId);
                if (!video) return;

                session.stream = e.streams[0];

                // ontrack fires once per track (video, then audio) with the same stream. Assigning
                // srcObject again restarts the load, aborting the first play() - which the catch
                // below used to take for blocked autoplay and mute a stream meant to have sound.
                if (video.srcObject === e.streams[0]) return;

                video.srcObject = e.streams[0];
                video.muted = !enableAudio;

                try {
                    await video.play();
                } catch (err) {
                    // Only a refusal to autoplay with sound is worth retrying muted.
                    if (err && err.name === 'NotAllowedError' && !video.muted) {
                        video.muted = true;
                        await video.play().catch(() => { });
                    }
                }
            };

            await pc.setRemoteDescription({ type: 'offer', sdp: sdpOffer });
            session.remoteDescSet = true;

            // Those that came before the offer, then those that came while it was being applied.
            const waiting = [...(earlyCandidates.get(sessionId) || []), ...session.pendingCandidates];
            earlyCandidates.delete(sessionId);
            session.pendingCandidates = [];
            for (const candidate of waiting) {
                await pc.addIceCandidate(candidate).catch(() => { });
            }

            const answer = await pc.createAnswer();
            await pc.setLocalDescription(answer);

            return answer.sdp;
        },

        async addIceCandidate(sessionId, candidateJson) {
            const candidate = JSON.parse(candidateJson);
            const session = sessions.get(sessionId);

            if (!session) {
                // Candidate raced ahead of the offer; buffer until receiveOffer runs.
                const buffered = earlyCandidates.get(sessionId) || [];
                buffered.push(candidate);
                earlyCandidates.set(sessionId, buffered);
                return;
            }

            if (session.remoteDescSet) {
                await session.pc.addIceCandidate(candidate).catch(() => { });
            } else {
                session.pendingCandidates.push(candidate);
            }
        },

        // The sound button on a staff page's live camera: the stream already carries the audio.
        setMuted(videoElementId, muted) {
            const video = document.getElementById(videoElementId);
            if (!video) return;
            video.muted = !!muted;
            if (!muted) {
                video.play().catch(() => { });
            }
        },

        stop(sessionId, videoElementId) {
            try {
                const session = sessions.get(sessionId);
                if (session) {
                    sessions.delete(sessionId);
                    clearTimeout(session.connectTimer);
                    if (session.disconnectTimer) {
                        clearTimeout(session.disconnectTimer);
                    }
                    try { session.pc.close(); } catch { }
                }
                earlyCandidates.delete(sessionId);

                // Only blank the element if it's showing this session: a replacement session on
                // the same element may already be live when an old one is cleaned up, including an
                // old one that never got a picture.
                const video = document.getElementById(videoElementId);
                if (video && session?.stream && video.srcObject === session.stream) {
                    video.srcObject = null;
                }
            } catch {
                // Cleanup must never throw.
            }
        }
    };
})();
