"use strict";

const assert = require("node:assert/strict");
const { execFileSync, spawn } = require("node:child_process");
const fs = require("node:fs");
const { createServer } = require("node:http");
const { tmpdir } = require("node:os");
const path = require("node:path");
const { once } = require("node:events");
const { chromium } = require(process.env.SOUND_RELAY_PLAYWRIGHT || "playwright-core");

const wait = ms => new Promise(resolve => setTimeout(resolve, ms));

async function until(description, action, timeout = 12000) {
    const end = Date.now() + timeout;
    while (Date.now() < end) {
        const result = await action();
        if (result) return result;
        await wait(100);
    }
    throw new Error(description);
}

function run(command, ...args) {
    return execFileSync(command, args, { encoding: "utf8", timeout: 2000, stdio: ["ignore", "pipe", "ignore"] }).trim();
}

async function main() {
    assert.equal(process.platform, "linux");
    const executable = path.resolve(process.argv[2]);
    const systemAudio = process.env.SOUND_RELAY_TEST_SYSTEM_AUDIO === "1";
    const chrome = process.env.SOUND_RELAY_CHROME || "/usr/bin/chromium";
    const folder = fs.mkdtempSync(path.join(tmpdir(), "sound-relay-desktop-"));
    const profile = path.join(folder, "browser");
    fs.writeFileSync(path.join(folder, "google-chrome"),
        '#!/bin/sh\nexec "$SOUND_RELAY_CHROME" --no-sandbox --user-data-dir="$SOUND_RELAY_TEST_PROFILE" "$@"\n',
        { mode: 0o700 });
    const fixture = createServer((req, res) => {
        const selected = req.url === "/chosen";
        res.writeHead(200, { "Content-Type": "text/html; charset=utf-8" });
        res.end(`<!doctype html><title>${selected ? "Sound Relay Selected Test Tab" : "Unselected test tab"}</title>`);
    });
    fixture.listen(0, "127.0.0.1");
    await once(fixture, "listening");
    let browser, app, listener;
    try {
        browser = await chromium.launchPersistentContext(profile, {
            executablePath: chrome, headless: false,
            args: ["--auto-select-tab-capture-source-by-title=Sound Relay Selected Test Tab",
                "--autoplay-policy=no-user-gesture-required"]
        });
        const origin = "http://127.0.0.1:" + fixture.address().port;
        const chosen = browser.pages()[0];
        const other = await browser.newPage();
        for (const [page, route, frequencies] of [
            [chosen, "/chosen", [1301, 1979]], [other, "/other", [3701, 4127]]
        ]) {
            if (systemAudio && page === other) continue;
            await page.goto(origin + route);
            await page.evaluate(async frequencies => {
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
            }, frequencies);
        }

        app = spawn(executable, [], { stdio: "inherit", env: {
            ...process.env, PATH: folder + ":" + process.env.PATH, SOUND_RELAY_CHROME: chrome,
            SOUND_RELAY_TEST_PROFILE: profile
        } });
        const window = await until("The Linux desktop window did not open.", () => {
            try { return run("xdotool", "search", "--onlyvisible", "--name", "^Sound Relay$").split("\n").find(Boolean); }
            catch { return null; }
        });
        const click = (x, y) => run("xdotool", "windowraise", window, "windowfocus", window,
            "mousemove", "--window", window, String(x), String(y), "click", "1");
        const shortcut = key => run("xdotool", "windowraise", window, "windowfocus", window, "key", key);
        const readClipboard = () => {
            try { return run("xclip", "-selection", "clipboard", "-o"); } catch { return ""; }
        };
        const readPassword = previous => until("The desktop did not copy a fresh listening password.", () => {
            shortcut("ctrl+shift+p");
            const value = readClipboard();
            return value !== previous && /^[a-f0-9]{16}$/i.test(value) && value;
        }, previous ? 35000 : 12000);
        const openPicker = () => {
            const page = browser.waitForEvent("page", { timeout: 10000 });
            click(520, 560);
            return page;
        };
        const choose = async picker => {
            await picker.getByRole("button", { name: "Choose tab" }).click();
            await picker.getByRole("button", { name: "Stop tab audio" }).waitFor();
            assert.equal(await picker.evaluate(() => location.hash), "");
        };
        const copyLink = () => until("The desktop did not copy a listening link.", () => {
            shortcut("ctrl+shift+l");
            const value = readClipboard();
            return /^https:\/\//.test(value) && value;
        }, 50000);

        let picker;
        if (systemAudio) {
            click(530, 40);
            shortcut("Home");
            shortcut("Down");
            shortcut("Return");
            await wait(800);
        }
        const password = await readPassword();
        if (systemAudio) click(520, 560);
        else {
            picker = await openPicker();
            await choose(picker);
            assert.equal(new URL(picker.url()).hostname, "127.0.0.1");
        }
        const link = await copyLink();
        assert.ok(new URL(link).hash);
        const host = new URL(link).hostname;
        const provider = host.endsWith(".trycloudflare.com") ? "Cloudflare"
            : host.endsWith(".app.lhr.life") ? "localhost.run" : "hosted relay";
        console.log(`PASS The Linux window copied a password and HTTPS invite for ${systemAudio ? "system audio" : "a selected tab"} via ${provider}`);

        listener = spawn(process.execPath, [path.join(__dirname, "ListenerChecks.cjs")], {
            stdio: ["ignore", "pipe", "inherit"],
            env: { ...process.env, SOUND_RELAY_TEST_LINK: link, SOUND_RELAY_TEST_PASSWORD: password,
                SOUND_RELAY_TEST_TAB: systemAudio ? "0" : "1", SOUND_RELAY_CHROME: chrome }
        });
        const result = once(listener, "exit");
        let streamed = "";
        listener.stdout.setEncoding("utf8");
        listener.stdout.on("data", text => {
            streamed += text;
            process.stdout.write(text);
        });
        await until("The browser listener never reached the end of playback checks.", () => {
            if (listener.exitCode !== null) throw new Error("The browser listener failed.");
            return streamed.includes("BROWSER READY");
        }, 150000);
        click(520, 560);
        assert.equal((await result)[0], 0);
        if (picker) await picker.getByText(/The desktop share ended/).waitFor();
        const nextPassword = await readPassword(password);
        console.log("PASS Stopping from the Linux window ended capture and rotated the password");
        if (systemAudio) {
            assert.ok(!run("pactl", "list", "short", "modules").includes("soundrelay_capture_"));
            console.log("PASS Stopping system sharing removed its private capture sink");
        }
        if (systemAudio || process.env.SOUND_RELAY_TEST_STOP_ONLY === "1") return;

        const nextPicker = await openPicker();
        await choose(nextPicker);
        await copyLink();
        await chosen.close();
        await nextPicker.getByText(/Tab sharing ended|The desktop share ended/).waitFor();
        await readPassword(nextPassword);
        assert.equal(await other.evaluate(() => window.fixtureAudio.state), "running");
        console.log("PASS Closing the selected tab ended the share while the other tab kept playing");
    } catch (error) {
        if (process.env.SOUND_RELAY_TEST_FAILURE_SCREEN) {
            try { run("scrot", "-o", process.env.SOUND_RELAY_TEST_FAILURE_SCREEN); } catch { }
        }
        throw error;
    } finally {
        listener?.kill();
        app?.kill();
        await browser?.close();
        fixture.close();
        fixture.closeAllConnections();
        fs.rmSync(folder, { recursive: true, force: true });
    }
}

main().catch(error => {
    console.error(String(error.stack || error).replace(/#[a-f0-9]{64}/gi, "#[redacted]"));
    process.exitCode = 1;
});
