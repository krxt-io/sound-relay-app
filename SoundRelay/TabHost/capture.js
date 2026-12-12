"use strict";

const button = document.querySelector("#capture");
const status = document.querySelector("#status");
const token = location.hash.slice(1);
let current;

if (!/^[0-9A-F]{64}$/.test(token)) {
    status.textContent = "Open the tab picker from the Sound Relay desktop app.";
} else if (!navigator.mediaDevices?.getDisplayMedia || !window.AudioWorkletNode) {
    status.textContent = "Open Sound Relay’s capture page in Chrome, Chromium, or Edge.";
} else {
    history.replaceState(null, "", location.pathname);
    status.textContent = "";
    button.disabled = false;
    button.addEventListener("click", () => {
        if (current) finish(current, "Tab sharing stopped.", true);
        else void start();
    });
    window.addEventListener("pagehide", () => {
        if (current) finish(current, "Tab sharing stopped.", true);
    });
}

async function start() {
    const share = {};
    current = share;
    button.disabled = true;
    status.textContent = "Waiting for your tab selection…";
    try {
        share.context = new AudioContext({ sampleRate: 48000, latencyHint: "interactive" });
        const resume = share.context.resume();
        void resume.catch(() => {});
        const controller = typeof CaptureController === "function" ? new CaptureController() : undefined;
        const media = await navigator.mediaDevices.getDisplayMedia({
            controller,
            video: { displaySurface: "browser" },
            audio: { suppressLocalAudioPlayback: false },
            selfBrowserSurface: "exclude",
            surfaceSwitching: "exclude",
            systemAudio: "exclude",
            windowAudio: "exclude",
            monitorTypeSurfaces: "exclude"
        });
        if (current !== share) {
            for (const track of media.getTracks()) track.stop();
            return;
        }
        share.media = media;
        const [video] = media.getVideoTracks();
        const [audio] = media.getAudioTracks();
        if (video?.getSettings().displaySurface !== "browser" || !audio) {
            finish(share, "Choose a browser tab and turn on tab audio.", false);
            return;
        }
        try { controller?.setFocusBehavior("focus-captured-surface"); }
        catch (error) { if (!(error instanceof DOMException)) throw error; }
        // The browser requires a display track for its picker. Only the audio track enters the graph.
        video.enabled = false;
        for (const track of [video, audio]) {
            track.addEventListener("ended", () => finish(share, "Tab sharing ended.", !!share.socket), { once: true });
        }

        await Promise.all([resume, share.context.audioWorklet.addModule("/pcm.js")]);
        if (current !== share) return;
        share.source = share.context.createMediaStreamSource(new MediaStream([audio]));
        share.processor = new AudioWorkletNode(share.context, "relay-pcm", { outputChannelCount: [1] });
        share.processor.onprocessorerror = () => finish(share, "The browser stopped processing tab audio.", !!share.socket);

        const socket = new WebSocket("ws://" + location.host + "/capture");
        share.socket = socket;
        status.textContent = "Connecting to Sound Relay…";
        share.timeout = setTimeout(() => finish(share, "The desktop share is unavailable. Start again from Sound Relay.", true), 6500);
        socket.onopen = () => socket.send(token);
        socket.onclose = () => finish(share, "The desktop share ended.", true);
        socket.onmessage = event => {
            if (event.data !== "ready" || current !== share) return;
            clearTimeout(share.timeout);
            share.processor.port.onmessage = ({ data }) => {
                if (socket.readyState === WebSocket.OPEN && socket.bufferedAmount < 960 * 2 * 4 * 8) socket.send(data);
            };
            share.source.connect(share.processor).connect(share.context.destination);
            button.textContent = "Stop tab audio";
            button.disabled = false;
            status.textContent = "Tab audio is live. Copy the listening link in the desktop app.";
        };
    } catch (error) {
        finish(share, error.name === "NotAllowedError"
            ? "No tab selected. Choose a tab when you’re ready."
            : "Couldn’t read tab audio. Try again in Chrome, Chromium, or Edge.", !!share.socket);
    }
}

function finish(share, message, final) {
    if (current !== share) return;
    current = undefined;
    clearTimeout(share.timeout);
    share.socket?.close();
    for (const track of share.media?.getTracks() ?? []) track.stop();
    share.source?.disconnect();
    share.processor?.disconnect();
    if (share.processor) share.processor.port.close();
    if (share.context) void share.context.close().catch(() => {});
    button.textContent = "Choose tab";
    button.disabled = final;
    status.textContent = final ? message + " Start a new share from Sound Relay to choose a tab." : message;
}
