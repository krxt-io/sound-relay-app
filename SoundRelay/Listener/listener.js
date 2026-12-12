"use strict";

const button = document.querySelector("#listen");
const password = document.querySelector("#password");
const credentials = document.querySelector("#credentials");
const status = document.querySelector("#status");
const controls = document.querySelector("#playback-controls");
const volume = document.querySelector("#volume");
const volumeValue = document.querySelector("#volume-value");
const mute = document.querySelector("#mute");
const format = document.querySelector("#audio-format");
const firstAudio = document.querySelector("#first-audio");
const lastRecovery = document.querySelector("#last-recovery");
const fragment = location.hash.slice(1);
const audioRate = 48000;
const nonceSize = 12;
const nativeLittleEndian = new Uint8Array(new Uint16Array([1]).buffer)[0] === 1;
const retryDelays = [350, 1000, 2000, 4000];
const sessionPath = /^\/s\/[a-f0-9]{32}$/.test(location.pathname) ? location.pathname : "";
const metrics = { timeToAudioMs: null, reconnectMs: null, underruns: 0, codec: null };
window.soundRelayDiagnostics = () => ({ ...metrics });
let current;
let muted = false;

volume.addEventListener("input", () => updateVolume());
mute.addEventListener("click", () => {
    muted = !muted;
    updateVolume();
});

function updateVolume(immediate = false) {
    const level = volume.valueAsNumber / 100;
    volumeValue.value = volume.value + "%";
    mute.setAttribute("aria-pressed", String(muted));
    if (!current) return;
    const { gain, context } = current;
    const value = muted ? 0 : level;
    const now = context.currentTime;
    gain.gain.cancelScheduledValues(now);
    if (immediate) gain.gain.setValueAtTime(value, now);
    else gain.gain.setTargetAtTime(value, now, 0.015);
}

function updateConnectionDetails() {
    format.textContent = { opus: "Stereo Opus", pcm: "Stereo PCM", "mu-law": "Stereo μ-law" }[metrics.codec] ?? "Connecting";
    firstAudio.textContent = metrics.timeToAudioMs === null ? "Waiting for audio" : metrics.timeToAudioMs + " ms";
    lastRecovery.textContent = metrics.reconnectMs === null ? "None yet" : metrics.reconnectMs + " ms";
}

if (!/^[0-9a-f]{64}$/i.test(fragment)) {
    status.textContent = "Open the complete private link from your host.";
} else if (!window.AudioContext || !globalThis.crypto?.subtle) {
    status.textContent = "Open the link in a current browser over HTTPS.";
} else {
    button.disabled = false;
    password.disabled = false;
    status.textContent = "";
    document.querySelector("#join").addEventListener("submit", event => {
        event.preventDefault();
        if (current) end(current, "You left the share.");
        else void join(password.value);
    });
}

async function join(value) {
    let stream;
    try {
        const context = new AudioContext({ latencyHint: "interactive", sampleRate: audioRate });
        Object.assign(metrics, { timeToAudioMs: null, reconnectMs: null, underruns: 0, codec: null });
        stream = { context, nodes: new Set(), queue: [], playing: false, next: 0, retries: 0,
            retryUntil: Date.now() + 15000, started: performance.now(), jitter: 0 };
        current = stream;
        stream.gain = context.createGain();
        stream.gain.connect(context.destination);
        updateVolume(true);
        credentials.hidden = true;
        password.disabled = true;
        password.value = "";
        button.textContent = "Leave";
        status.textContent = "Connecting…";

        await Promise.all([context.resume(), prepareCredentials(stream, value), prepareOpus(stream)]);
        if (current !== stream) return;
        connect(stream);
    } catch {
        if (stream) end(stream, "Couldn’t start audio. Try again in your browser.");
        else status.textContent = "Couldn’t open your browser’s audio output.";
    }
}

const opusConfig = { codec: "opus", sampleRate: audioRate, numberOfChannels: 2 };

async function prepareOpus(stream) {
    if (!window.AudioDecoder || !window.AudioWorkletNode || !stream.context.audioWorklet) return;
    try {
        if (!(await AudioDecoder.isConfigSupported(opusConfig)).supported) return;
        await stream.context.audioWorklet.addModule("/playback.js");
        if (current !== stream) return;
        stream.player = new AudioWorkletNode(stream.context, "relay-playback", {
            numberOfInputs: 0, outputChannelCount: [2]
        });
        stream.player.port.onmessage = ({ data }) => {
            if (current !== stream) return;
            if (data === "underrun") metrics.underruns++;
            if (data === "playing" && stream.socket?.readyState === WebSocket.OPEN) markPlaying(stream);
        };
        stream.player.connect(stream.gain);
    } catch {
        stream.player?.disconnect();
        stream.player = undefined;
    }
}

function openDecoder(stream) {
    stream.decoder = new AudioDecoder({
        output(data) {
            try {
                if (current !== stream || stream.decoder !== decoder || data.sampleRate !== audioRate) return;
                const left = new Float32Array(data.numberOfFrames);
                const right = new Float32Array(data.numberOfFrames);
                data.copyTo(left, { planeIndex: 0, format: "f32-planar" });
                data.copyTo(right, { planeIndex: 1, format: "f32-planar" });
                const target = Math.round(Math.min(210, 65 + stream.jitter * 5) * 48);
                const discontinuity = stream.expectedTimestamp !== undefined && data.timestamp !== stream.expectedTimestamp;
                stream.expectedTimestamp = data.timestamp + Math.round(data.numberOfFrames * 1000000 / data.sampleRate);
                stream.player.port.postMessage({ left, right, target, discontinuity }, [left.buffer, right.buffer]);
            } finally { data.close(); }
        },
        error() {
            if (current !== stream || stream.decoder !== decoder) return;
            stream.player?.disconnect();
            stream.player = undefined;
            if (stream.socket) disconnected(stream, stream.socket);
        }
    });
    const decoder = stream.decoder;
    decoder.configure(opusConfig);
}

async function prepareCredentials(stream, value) {
    const salt = Uint8Array.from(fragment.match(/../g), pair => parseInt(pair, 16));
    const input = new TextEncoder().encode(value);
    try {
        const passwordKey = await crypto.subtle.importKey("raw", input, "PBKDF2", false, ["deriveBits"]);
        const material = new Uint8Array(await crypto.subtle.deriveBits(
            { name: "PBKDF2", salt, iterations: 600000, hash: "SHA-256" }, passwordKey, 512));
        try {
            stream.key = await crypto.subtle.importKey("raw", material.subarray(0, 32), "AES-GCM", false, ["decrypt"]);
            stream.proof = Array.from(material.subarray(32), byte => byte.toString(16).padStart(2, "0")).join("").toUpperCase();
        } finally { material.fill(0); }
    } finally { input.fill(0); }
}

function connect(stream) {
    const scheme = location.protocol === "https:" ? "wss:" : "ws:";
    const route = sessionPath + "/stream";
    const socket = new WebSocket(scheme + "//" + location.host + route + (stream.player ? "?audio=opus" : ""));
    stream.socket = socket;
    socket.binaryType = "arraybuffer";
    let ready = false;
    stream.timeout = setTimeout(() => disconnected(stream, socket), stream.joined ? 8000 : 5000);
    socket.onopen = () => {
        if (current === stream && stream.socket === socket) socket.send(stream.proof);
    };
    socket.onmessage = event => {
        if (current !== stream || stream.socket !== socket) return;
        if (!ready && event.data === "invalid") {
            disconnected(stream, socket, 1008);
        } else if (!ready && event.data === "opus-required") {
            end(stream, "This relay requires a browser with Opus audio support. Try Chrome or Edge.");
        } else if (!ready && (event.data === "ready" || event.data === "ready-compact" || event.data === "ready-opus")) {
            clearTimeout(stream.timeout);
            stream.lastMessage = Date.now();
            stream.watchdog = setInterval(() => {
                if (Date.now() - stream.lastMessage > 6500) disconnected(stream, socket);
            }, 1000);
            ready = stream.joined = true;
            stream.compact = event.data === "ready-compact";
            stream.opus = event.data === "ready-opus";
            metrics.codec = stream.opus ? "opus" : stream.compact ? "mu-law" : "pcm";
            controls.hidden = false;
            updateConnectionDetails();
            if (stream.opus) openDecoder(stream);
            stream.retries = 0;
            stream.retryUntil = 0;
            status.textContent = "Connected. Waiting for audio…";
        } else if (ready && event.data === "ended") {
            end(stream, "Sharing ended.");
        } else if (ready && event.data === "ping") {
            stream.lastMessage = Date.now();
        } else if (ready && event.data instanceof ArrayBuffer) {
            stream.lastMessage = Date.now();
            if (stream.queue.length === 24) stream.queue.shift();
            stream.queue.push(event.data);
            void decode(stream);
        }
    };
    socket.onclose = event => disconnected(stream, socket, event.code);
}

function disconnected(stream, socket, code) {
    if (current !== stream || stream.socket !== socket) return;
    if (code === 4001) {
        end(stream, "Sharing ended.");
        return;
    }
    if (code === 1008) {
        end(stream, "The password or listening link is incorrect.");
        password.focus();
        return;
    }
    const now = Date.now();
    if (stream.joined && stream.reconnecting === undefined) stream.reconnecting = performance.now();
    if (!stream.retryUntil) stream.retryUntil = now + 120000;
    if (now >= stream.retryUntil) {
        end(stream, "Couldn’t connect. Check whether your host is still sharing.");
        return;
    }

    stream.socket = undefined;
    socket.close();
    clearTimeout(stream.timeout);
    clearInterval(stream.watchdog);
    stream.queue.length = 0;
    resetPlayback(stream);
    stream.playing = false;
    status.textContent = stream.joined ? "Connection interrupted. Reconnecting…" : "Still connecting…";
    if (stream.joined && sessionPath && !stream.checkingStatus) void checkSessionStatus(stream);
    const delay = retryDelays[Math.min(stream.retries++, retryDelays.length - 1)] * (0.75 + Math.random() * 0.5);
    stream.timeout = setTimeout(() => {
        if (Date.now() < stream.retryUntil) {
            if (sessionPath && !stream.checkingStatus) void checkSessionStatus(stream);
            connect(stream);
        }
        else end(stream, "Couldn’t connect. Check whether your host is still sharing.");
    }, Math.min(delay, stream.retryUntil - now));
}

async function checkSessionStatus(stream) {
    stream.checkingStatus = true;
    try {
        const response = await fetch(sessionPath + "/status", { cache: "no-store", signal: AbortSignal.timeout(7000) });
        if (current === stream && response.status === 410) end(stream, "Sharing ended.");
    } catch { /* Keep reconnecting when the relay is unreachable. */ }
    finally { stream.checkingStatus = false; }
}

async function decode(stream) {
    if (stream.decoding) return;
    stream.decoding = true;
    try {
        while (current === stream && stream.queue.length) {
            const socket = stream.socket;
            const bytes = stream.queue.shift();
            if (bytes.byteLength <= nonceSize + 16 || bytes.byteLength > nonceSize + 16 + 192000) continue;
            const nonce = new Uint8Array(bytes, 0, nonceSize);
            const encrypted = new Uint8Array(bytes, nonceSize);
            const pcm = await crypto.subtle.decrypt({ name: "AES-GCM", iv: nonce }, stream.key, encrypted);
            if (current !== stream || stream.socket !== socket) continue;
            if (stream.opus && pcm.byteLength > 4) {
                const sequence = new DataView(pcm).getUint32(0, true);
                const arrival = performance.now();
                if (stream.sequence !== undefined) {
                    const gap = (sequence - stream.sequence) >>> 0;
                    if (!gap || gap > 0x7fffffff) continue;
                    const variation = Math.abs(arrival - stream.arrival - gap * 20);
                    stream.jitter += (Math.min(100, variation) - stream.jitter) / 12;
                } else stream.firstSequence = sequence;
                stream.sequence = sequence;
                stream.arrival = arrival;
                if (stream.decoder.decodeQueueSize < 12) stream.decoder.decode(new EncodedAudioChunk({
                    type: "key", timestamp: ((sequence - stream.firstSequence) >>> 0) * 20000, data: new Uint8Array(pcm, 4)
                }));
            } else if (!stream.opus && pcm.byteLength % (stream.compact ? 2 : 4) === 0) schedule(stream, pcm);
        }
    } catch {
        end(stream, "Couldn’t read the audio. Ask your host for a new link.");
    } finally {
        stream.decoding = false;
    }
}

function schedule(stream, pcm) {
    const { context, nodes } = stream;
    const time = context.currentTime;
    if (stream.next > time + 0.65) resetPlayback(stream);
    if (stream.next < time + 0.025) stream.next = time + 0.15;

    const frames = pcm.byteLength / (stream.compact ? 2 : 4);
    const buffer = context.createBuffer(2, frames, stream.compact ? audioRate / 2 : audioRate);
    const left = buffer.getChannelData(0);
    const right = buffer.getChannelData(1);
    if (stream.compact) {
        const samples = new Uint8Array(pcm);
        for (let frame = 0; frame < frames; frame++) {
            left[frame] = decodeMuLaw(samples[frame * 2]);
            right[frame] = decodeMuLaw(samples[frame * 2 + 1]);
        }
    } else if (nativeLittleEndian) {
        const samples = new Int16Array(pcm);
        for (let frame = 0; frame < frames; frame++) {
            left[frame] = samples[frame * 2] / 32768;
            right[frame] = samples[frame * 2 + 1] / 32768;
        }
    } else {
        const samples = new DataView(pcm);
        for (let frame = 0; frame < frames; frame++) {
            left[frame] = samples.getInt16(frame * 4, true) / 32768;
            right[frame] = samples.getInt16(frame * 4 + 2, true) / 32768;
        }
    }

    const node = context.createBufferSource();
    node.buffer = buffer;
    node.connect(stream.gain);
    nodes.add(node);
    node.onended = () => {
        nodes.delete(node);
        node.disconnect();
    };
    node.start(stream.next);
    stream.next += buffer.duration;
    markPlaying(stream);
}

function markPlaying(stream) {
    if (!stream.playing) {
        stream.playing = true;
        if (metrics.timeToAudioMs === null) metrics.timeToAudioMs = Math.round(performance.now() - stream.started);
        if (stream.reconnecting !== undefined) {
            metrics.reconnectMs = Math.round(performance.now() - stream.reconnecting);
            stream.reconnecting = undefined;
        }
        status.textContent = "Listening live.";
        updateConnectionDetails();
    }
}

function decodeMuLaw(code) {
    const bits = ~code & 255;
    const magnitude = ((((bits & 15) << 3) + 132) << ((bits >> 4) & 7)) - 132;
    return (bits & 128 ? -magnitude : magnitude) / 32768;
}

function resetPlayback(stream) {
    if (stream.decoder && stream.decoder.state !== "closed") stream.decoder.close();
    stream.decoder = undefined;
    stream.sequence = undefined;
    stream.expectedTimestamp = undefined;
    stream.player?.port.postMessage("reset");
    for (const node of stream.nodes) {
        node.onended = null;
        node.stop();
        node.disconnect();
    }
    stream.nodes.clear();
    stream.next = 0;
}

function end(stream, message) {
    if (current !== stream) return;
    current = undefined;
    clearTimeout(stream.timeout);
    clearInterval(stream.watchdog);
    stream.socket?.close();
    stream.queue.length = 0;
    resetPlayback(stream);
    stream.player?.port.close();
    stream.gain?.disconnect();
    void stream.context.close().catch(() => {});
    credentials.hidden = false;
    controls.hidden = true;
    password.disabled = false;
    button.textContent = "Start listening";
    status.textContent = message;
}
