"use strict";

const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

let Processor;
const messages = [];
vm.runInNewContext(fs.readFileSync(path.join(__dirname, "../SoundRelay/Listener/playback.js"), "utf8"), {
    AudioWorkletProcessor: class {
        port = { postMessage: message => messages.push(message) };
    },
    registerProcessor: (_name, type) => { Processor = type; }
});

const player = new Processor();
const target = 3840;
function add(frames, value, discontinuity = false) {
    const left = new Float32Array(frames).fill(value);
    const right = new Float32Array(frames).fill(-value);
    player.port.onmessage({ data: { left, right, target, discontinuity } });
}
function render() {
    const left = new Float32Array(128);
    const right = new Float32Array(128);
    player.process([], [[left, right]]);
    assert.ok(left.every((sample, index) => Math.abs(sample + right[index]) < 1e-6));
    return left;
}

add(target, 0.6);
assert.ok(render()[127] > 0.59, "Playback should fade in without changing the stereo balance.");

let credit = 0;
for (let block = 0; block < 11000; block++) {
    credit += 128 * 1.001;
    if (credit >= 960) {
        add(960, 0.6);
        credit -= 960;
    }
    render();
}
assert.ok(player.buffered < 8400, "Clock recovery should keep the queue near its target.");
assert.ok(!messages.includes("underrun"));
console.log("PASS Adaptive playback handled 29 seconds of clock drift without an underrun");

add(500, -0.6, true);
let previous = 0.6;
let switched = false;
for (let block = 0; block < 80 && !switched; block++) {
    for (const sample of render()) {
        assert.ok(Math.abs(sample - previous) < 0.045, "A packet discontinuity must not make a sudden waveform jump.");
        previous = sample;
        if (sample < -0.59) { switched = true; break; }
    }
}
assert.ok(switched, "Playback should reach the newest packet after crossfading.");
for (let block = 0; block < 12; block++) render();
assert.ok(messages.includes("underrun"));
assert.ok(player.underrunReserve > 0, "Rebuffering should temporarily increase its reserve.");
console.log("PASS A packet gap crossfades, and an underrun increases the next playback reserve");
