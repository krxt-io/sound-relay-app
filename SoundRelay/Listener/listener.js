"use strict";

const button = document.querySelector("#listen");
const status = document.querySelector("#status");
const fragment = location.hash.slice(1);
const audioRate = 48000;
const nonceSize = 12;
const retryDelays = [500, 1500, 3500, 8000];
let current;

if (!/^[0-9a-f]{64}$/i.test(fragment)) {
    status.textContent = "Open the complete private link from your host.";
} else if (!window.AudioContext || !globalThis.crypto?.subtle) {
    status.textContent = "Open the link in a current browser over HTTPS.";
} else {
    button.disabled = false;
    status.textContent = "Click Start listening when you’re ready.";
    button.addEventListener("click", () => {
        if (current) end(current, "You left the share.");
        else void join();
    });
}

async function join() {
    let stream;
    try {
        const context = new AudioContext({ latencyHint: "interactive" });
        stream = { context, nodes: new Set(), queue: [], playing: false, next: 0, retries: 0, retryUntil: Date.now() + 15000 };
        current = stream;
        button.textContent = "Leave";
        status.textContent = "Connecting…";

        const bytes = Uint8Array.from(fragment.match(/../g), pair => parseInt(pair, 16));
        const [, key, hash] = await Promise.all([
            context.resume(),
            crypto.subtle.importKey("raw", bytes, "AES-GCM", false, ["decrypt"]),
            crypto.subtle.digest("SHA-256", bytes)
        ]);
        if (current !== stream) return;
        stream.key = key;
        stream.proof = Array.from(new Uint8Array(hash), byte => byte.toString(16).padStart(2, "0")).join("").toUpperCase();
        connect(stream);
    } catch {
        if (stream) end(stream, "Couldn’t start audio. Try again in your browser.");
        else status.textContent = "Couldn’t open your browser’s audio output.";
    }
}

function connect(stream) {
    const scheme = location.protocol === "https:" ? "wss:" : "ws:";
    const socket = new WebSocket(scheme + "//" + location.host + "/stream");
    stream.socket = socket;
    socket.binaryType = "arraybuffer";
    let ready = false;
    stream.timeout = setTimeout(() => disconnected(stream, socket), stream.joined ? 8000 : 5000);
    socket.onopen = () => {
        if (current === stream && stream.socket === socket) socket.send(stream.proof);
    };
    socket.onmessage = event => {
        if (current !== stream || stream.socket !== socket) return;
        if (!ready && event.data === "ready") {
            clearTimeout(stream.timeout);
            stream.lastMessage = Date.now();
            stream.watchdog = setInterval(() => {
                if (Date.now() - stream.lastMessage > 15000) disconnected(stream, socket);
            }, 3000);
            ready = stream.joined = true;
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
    if (code === 1008) {
        end(stream, "This listening link is invalid or has expired.");
        return;
    }
    const now = Date.now();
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
    const delay = retryDelays[Math.min(stream.retries++, retryDelays.length - 1)];
    stream.timeout = setTimeout(() => {
        if (Date.now() < stream.retryUntil) connect(stream);
        else end(stream, "Couldn’t connect. Check whether your host is still sharing.");
    }, Math.min(delay, stream.retryUntil - now));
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
            if (current === stream && stream.socket === socket && pcm.byteLength % 4 === 0) schedule(stream, pcm);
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

    const frames = pcm.byteLength / 4;
    const samples = new DataView(pcm);
    const buffer = context.createBuffer(2, frames, audioRate);
    for (let channel = 0; channel < 2; channel++) {
        const output = buffer.getChannelData(channel);
        for (let i = 0; i < frames; i++) output[i] = samples.getInt16((2 * i + channel) * 2, true) / 32768;
    }

    const node = context.createBufferSource();
    node.buffer = buffer;
    node.connect(context.destination);
    nodes.add(node);
    node.onended = () => {
        nodes.delete(node);
        node.disconnect();
    };
    node.start(stream.next);
    stream.next += buffer.duration;
    if (!stream.playing) {
        stream.playing = true;
        status.textContent = "Listening live.";
    }
}

function resetPlayback(stream) {
    for (const node of stream.nodes) node.stop();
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
    void stream.context.close().catch(() => {});
    button.textContent = "Start listening";
    status.textContent = message;
}
