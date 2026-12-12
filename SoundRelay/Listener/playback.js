"use strict";

class RelayPlayback extends AudioWorkletProcessor {
    queue = [];
    buffered = 0;
    offset = 0;
    fraction = 0;
    target = 5760;
    underrunReserve = 0;
    rate = 1;
    running = false;
    gain = 0;
    lastLeft = 0;
    lastRight = 0;
    blend = 0;
    blendLeft = 0;
    blendRight = 0;

    constructor() {
        super();
        this.port.onmessage = ({ data }) => {
            if (data === "reset") {
                this.queue.length = 0;
                this.buffered = 0;
                this.offset = 0;
                this.fraction = 0;
                this.rate = 1;
                this.blend = 0;
                this.running = false;
                return;
            }
            this.target = data.target;
            this.queue.push(data);
            this.buffered += data.left.length;
            const overflow = this.buffered > 14400;
            while (this.buffered > 14400 && this.queue.length > 1) {
                this.buffered -= this.queue.shift().left.length - this.offset;
                this.offset = 0;
                this.fraction = 0;
            }
            if (overflow) this.queue[0].discontinuity = true;
        };
    }

    process(_inputs, outputs) {
        const [left, right] = outputs[0];
        if (!left || !right) return true;
        const threshold = this.target + this.underrunReserve;
        if (!this.running && this.buffered >= threshold) {
            this.running = true;
            this.port.postMessage("playing");
        }
        if (this.running) {
            const correction = Math.max(-0.003, Math.min(0.003, (this.buffered - threshold) / 960000));
            this.rate += (1 + correction - this.rate) * 0.015;
            this.underrunReserve = Math.max(0, this.underrunReserve - left.length / 200);
        }
        for (let i = 0; i < left.length; i++) {
            if (this.running && this.buffered === 0) {
                this.running = false;
                this.underrunReserve = Math.min(2880, this.underrunReserve + 960);
                this.port.postMessage("underrun");
            }
            if (this.running) {
                const packet = this.queue[0];
                if (packet.discontinuity && this.offset === 0) {
                    this.blendLeft = this.lastLeft;
                    this.blendRight = this.lastRight;
                    this.blend = 96;
                    packet.discontinuity = false;
                }
                const nextOffset = this.offset + 1;
                const following = this.queue[1];
                const a = packet.left[this.offset];
                const b = packet.right[this.offset];
                const nextLeft = packet.left[nextOffset] ?? (following && !following.discontinuity ? following.left[0] : a);
                const nextRight = packet.right[nextOffset] ?? (following && !following.discontinuity ? following.right[0] : b);
                this.lastLeft = a + (nextLeft - a) * this.fraction;
                this.lastRight = b + (nextRight - b) * this.fraction;
                if (this.blend > 0) {
                    const mix = this.blend-- / 96;
                    this.lastLeft += (this.blendLeft - this.lastLeft) * mix;
                    this.lastRight += (this.blendRight - this.lastRight) * mix;
                }
                this.fraction += this.rate;
                while (this.fraction >= 1 && this.buffered > 0) {
                    this.fraction--;
                    this.buffered--;
                    if (++this.offset !== this.queue[0].left.length) continue;
                    this.queue.shift();
                    this.offset = 0;
                    if (this.queue[0]?.discontinuity) {
                        this.fraction = 0;
                        break;
                    }
                }
                if (this.buffered === 0) this.fraction = 0;
            }
            this.gain = this.running ? Math.min(1, this.gain + 0.0125) : Math.max(0, this.gain - 0.0125);
            left[i] = this.lastLeft * this.gain;
            right[i] = this.lastRight * this.gain;
        }
        return true;
    }
}

registerProcessor("relay-playback", RelayPlayback);
