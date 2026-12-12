"use strict";

const assert = require("node:assert/strict");
const { createServer } = require("node:http");
const path = require("node:path");
const { once } = require("node:events");
const readline = require("node:readline");
const { chromium } = require(process.env.SOUND_RELAY_PLAYWRIGHT || "playwright-core");

async function main() {
    const command = readline.createInterface({ input: process.stdin });
    const close = once(command, "line");
    let host;
    const fixture = createServer((request, response) => {
        const picked = request.url === "/chosen";
        response.writeHead(200, { "Content-Type": "text/html; charset=utf-8" });
        response.end(`<!doctype html><title>${picked ? "Sound Relay Selected Test Tab" : "Unselected Sound Relay Test Tab"}</title>`);
    });
    fixture.listen(0, "127.0.0.1");
    await once(fixture, "listening");
    try {
        host = await chromium.launch({
            executablePath: process.env.SOUND_RELAY_CHROME ||
                path.join(process.env.ProgramFiles, "Google", "Chrome", "Application", "chrome.exe"),
            headless: false,
            args: ["--auto-select-tab-capture-source-by-title=Sound Relay Selected Test Tab", "--autoplay-policy=no-user-gesture-required"]
        });
        const context = await host.newContext();
        const chosen = await context.newPage();
        const other = await context.newPage();
        const origin = "http://127.0.0.1:" + fixture.address().port;
        for (const [tab, route, frequencies] of [
            [chosen, "/chosen", [1301, 1979]], [other, "/other", [3701, 4127]]
        ]) {
            await tab.goto(origin + route);
            await tab.evaluate(async frequencies => {
                const audio = new AudioContext();
                const stereo = audio.createChannelMerger(2);
                for (const [index, frequency] of frequencies.entries()) {
                    const tone = audio.createOscillator();
                    const gain = audio.createGain();
                    tone.frequency.value = frequency;
                    gain.gain.value = 0.025;
                    tone.connect(gain).connect(stereo, 0, index);
                    tone.start();
                }
                stereo.connect(audio.destination);
                await audio.resume();
                window.fixtureAudio = audio;
                if (audio.state !== "running") throw new Error("The test tone is not playing.");
            }, frequencies);
        }
        const picker = await context.newPage();
        await picker.addInitScript(() => {
            const setFocusBehavior = CaptureController.prototype.setFocusBehavior;
            CaptureController.prototype.setFocusBehavior = function (behavior) {
                setFocusBehavior.call(this, behavior);
                window.captureFocusBehavior = behavior;
            };
        });
        await picker.goto(process.env.SOUND_RELAY_TEST_CAPTURE);
        await picker.getByRole("button", { name: "Choose tab" }).click();
        await picker.getByRole("button", { name: "Stop tab audio" }).waitFor({ timeout: 15000 });
        assert.equal(await picker.evaluate(() => location.hash), "");
        assert.equal(await picker.evaluate(() => window.captureFocusBehavior), "focus-captured-surface");
        console.log("PASS Chrome accepted the request to focus the selected tab");
        console.log("PASS Chrome's native picker captured the selected tab and removed the local setup secret from the address bar");
        console.log("CAPTURE READY");
        const [message] = await close;
        assert.equal(message, "close-tab");
        await chosen.close();
        await picker.getByText(/Tab sharing ended|The desktop share ended/).waitFor({ timeout: 10000 });
        assert.ok(await other.evaluate(() => window.fixtureAudio.state === "running"));
        console.log("PASS Closing the captured tab released capture while the other tab kept playing");
    } finally {
        command.close();
        await host?.close();
        fixture.close();
    }
}

main().catch(error => {
    console.error(String(error.stack || error).replace(/#[a-f0-9]{64}/gi, "#[redacted]"));
    process.exitCode = 1;
});
