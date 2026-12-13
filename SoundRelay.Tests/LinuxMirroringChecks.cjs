"use strict";

const assert = require("node:assert/strict");
const { execFileSync, spawn } = require("node:child_process");
const { setTimeout: wait } = require("node:timers/promises");

const run = (tool, ...args) => execFileSync(tool, args, { encoding: "utf8", timeout: 3000 }).trim();
const routes = () => JSON.parse(run("pactl", "-f", "json", "list", "modules"))
    .filter(module => module.name === "module-loopback" && module.argument.includes("SoundRelay-"));
const audio = ["--raw", "--format=float32le", "--rate=48000", "--channels=2", "--latency-msec=40"];

async function until(check, message) {
    const deadline = Date.now() + 15000;
    while (Date.now() < deadline) {
        try {
            const result = check();
            if (result) return result;
        } catch { }
        await wait(100);
    }
    throw new Error(message);
}

function hasTone(bytes, frequency, channel) {
    let real = 0, imaginary = 0;
    const count = Math.floor(bytes.length / 8);
    for (let index = 0; index < count; index++) {
        const sample = bytes.readFloatLE((index * 2 + channel) * 4);
        const angle = index * 2 * Math.PI * frequency / 48000;
        real += sample * Math.cos(angle);
        imaginary += sample * Math.sin(angle);
    }
    return Math.hypot(real, imaginary) / count > 0.005;
}

async function hear(device) {
    const process = spawn("parec", [...audio, "--device=" + device + ".monitor"]);
    const chunks = [];
    let size = 0;
    process.stdout.on("data", chunk => {
        chunks.push(chunk);
        size += chunk.length;
        while (size > 96000 && chunks.length > 1) size -= chunks.shift().length;
    });
    try {
        await until(() => {
            if (size < 48000) return false;
            const recorded = Buffer.concat(chunks);
            return hasTone(recorded, 1301, 0) && hasTone(recorded, 1979, 1);
        }, `The ${device} monitor did not receive both stereo tones.`);
    } finally { process.kill(); }
}

async function main() {
    const app = spawn(process.argv[2], [], { stdio: "inherit" });
    const player = spawn("pacat", [...audio, "--device=fixture"]);
    player.stdin.on("error", () => {});
    let frame = 0;
    let stopPlayback;
    const tone = setInterval(() => {
        if (player.stdin.writableNeedDrain) return;
        const data = Buffer.alloc(960 * 8);
        for (let index = 0; index < 960; index++, frame++) {
            data.writeFloatLE(0.05 * Math.sin(frame * 2 * Math.PI * 1301 / 48000), index * 8);
            data.writeFloatLE(0.05 * Math.sin(frame * 2 * Math.PI * 1979 / 48000), index * 8 + 4);
        }
        player.stdin.write(data);
    }, 20);
    try {
        const window = await until(() => run("xdotool", "search", "--onlyvisible", "--name", "^Sound Relay$").split("\n")[0],
            "The installed Linux window did not open.");
        const click = (x, y) => run("xdotool", "windowraise", window, "windowfocus", window,
            "mousemove", "--window", window, String(x), String(y), "click", "1");
        click(530, 40);
        run("xdotool", "key", "End", "Return");
        await wait(800);
        click(135, 270);
        click(135, 300);
        click(520, 560);
        stopPlayback = () => click(520, 560);
        await until(() => routes().length === 2, "The Linux window did not route to both virtual outputs.");
        assert.ok(routes().every(route => route.argument.includes("source_dont_move=true") &&
            route.argument.includes("sink_dont_move=true")));
        await wait(500);
        await Promise.all([hear("output_a"), hear("output_b")]);
        console.log("PASS The installed desktop mirrored stereo audio to two independent Linux outputs");
        click(520, 560);
        stopPlayback = undefined;
        await until(() => routes().length === 0, "The Linux window did not remove its routes on stop.");
        await hear("fixture");
        console.log("PASS Stopping removed both routes and left the original audio playing");

        click(520, 560);
        stopPlayback = () => click(520, 560);
        await until(() => routes().length === 2, "The two Linux routes did not restart.");
        const unplug = run("pactl", "list", "short", "modules").split("\n")
            .find(line => line.includes("sink_name=output_b ")).split("\t")[0];
        run("pactl", "unload-module", unplug);
        await until(() => routes().length === 0, "An unplugged output left a Linux route running.");
        stopPlayback = undefined;
        console.log("PASS Removing one playback device ended the session and cleaned up the other route");
    } catch (error) {
        if (process.env.SOUND_RELAY_TEST_FAILURE_SCREEN) {
            try { run("scrot", "-o", process.env.SOUND_RELAY_TEST_FAILURE_SCREEN); } catch { }
        }
        throw error;
    } finally {
        if (stopPlayback) {
            try {
                stopPlayback();
                await until(() => routes().length === 0, "Test routes are still present.");
            } catch { }
        }
        clearInterval(tone);
        player.kill();
        app.kill();
    }
}

main().catch(error => {
    console.error(error);
    process.exitCode = 1;
});
