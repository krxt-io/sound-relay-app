"use strict";

const assert = require("node:assert/strict");
const { execFileSync } = require("node:child_process");
const { lookup } = require("node:dns/promises");
const net = require("node:net");
const path = require("node:path");
const { chromium } = require(process.env.SOUND_RELAY_PLAYWRIGHT || "playwright-core");

async function main() {
    const invite = new URL(process.env.SOUND_RELAY_TEST_LINK);
    const password = process.env.SOUND_RELAY_TEST_PASSWORD;
    const tab = process.env.SOUND_RELAY_TEST_TAB === "1";
    const localTls = invite.hostname === "localhost" && process.env.SOUND_RELAY_TEST_LOCAL_TLS === "1";
    const options = {
        executablePath: process.env.SOUND_RELAY_CHROME ||
            path.join(process.env.ProgramFiles, "Google", "Chrome", "Application", "chrome.exe"),
        headless: true,
        args: ["--mute-audio"]
    };
    if (localTls) options.args.push("--ignore-certificate-errors-spki-list=" + process.env.SOUND_RELAY_TEST_LOCAL_PIN);

    if (invite.protocol === "https:" && !localTls) {
        assert.match(invite.hostname, /^[a-z0-9-]+\.(trycloudflare\.com|app\.lhr\.life)$/);
        try {
            await lookup(invite.hostname);
        } catch {
            const query = new URL("https://1.1.1.1/dns-query");
            query.searchParams.set("name", invite.hostname);
            query.searchParams.set("type", "A");
            const curl = process.platform === "win32" ? "curl.exe" : "curl";
            const text = execFileSync(curl, ["-fsS", "--max-time", "8", "-H", "accept: application/dns-json", query.href], { encoding: "utf8" });
            const records = JSON.parse(text);
            const address = records.Answer?.find(record => record.type === 1 && net.isIPv4(record.data))?.data;
            assert.ok(address, "The public tunnel hostname must have a public DNS answer.");
            options.args.push("--host-resolver-rules=MAP " + invite.hostname + " " + address);
            console.log("Using the public DNS answer in this test browser only.");
        }
    }

    const browser = await chromium.launch(options);
    try {
        const isolated = await browser.newContext({ ignoreHTTPSErrors: localTls });
        await isolated.addInitScript(() => {
            const original = AudioBufferSourceNode.prototype.start;
            const createGain = AudioContext.prototype.createGain;
            AudioContext.prototype.createGain = function () {
                const output = createGain.call(this);
                window.outputGain = output.gain;
                return output;
            };
            window.WebSocket = new Proxy(window.WebSocket, {
                construct(target, args) {
                    const socket = Reflect.construct(target, args);
                    window.lastListenerSocket = socket;
                    return socket;
                }
            });
            window.stereoHits = 0;
            window.otherHits = 0;
            function hasTone(data, frequency, sampleRate) {
                const c = 2 * Math.cos(2 * Math.PI * frequency / sampleRate);
                let current = 0;
                let previous = 0;
                for (const sample of data) {
                    const next = sample + c * current - previous;
                    previous = current;
                    current = next;
                }
                const energy = current * current + previous * previous - c * current * previous;
                return energy > (data.length * 0.0016 / 2) ** 2;
            }
            function sample(left, right, rate) {
                if (hasTone(left, 1301, rate) && hasTone(right, 1979, rate)) window.stereoHits++;
                if (hasTone(left, 3701, rate) && hasTone(right, 4127, rate)) window.otherHits++;
            }
            const post = MessagePort.prototype.postMessage;
            MessagePort.prototype.postMessage = function (data, ...args) {
                if (data?.left instanceof Float32Array && data?.right instanceof Float32Array)
                    sample(data.left, data.right, 48000);
                return post.call(this, data, ...args);
            };
            AudioBufferSourceNode.prototype.start = function (...args) {
                const data = this.buffer;
                if (data?.numberOfChannels === 2 && this.context.state === "running")
                    sample(data.getChannelData(0), data.getChannelData(1), data.sampleRate);
                return original.apply(this, args);
            };
        });

        const first = await isolated.newPage();
        if (localTls) {
            first.on("console", message => {
                if (message.type() === "error") console.error("Browser: " + message.text().replace(/#[a-f0-9]{64}/gi, "#[redacted]"));
            });
            first.on("pageerror", error => console.error("Page: " + error.message));
        }
        let stall = false;
        let suppressEnded = false;
        let blockedAttempts = 0;
        let route;
        let upstream;
        if (localTls) await first.route(/\/status$/, async request => {
            if (suppressEnded) await new Promise(resolve => setTimeout(resolve, 3000));
            await request.continue().catch(() => {});
        });
        await first.routeWebSocket(/\/stream(?:\?.*)?$/, socket => {
            if (stall) {
                blockedAttempts++;
                socket.close({ code: 4000, reason: "Test network outage" });
                return;
            }
            route = socket;
            upstream = route.connectToServer();
            upstream.onMessage(message => {
                if (!stall && !(suppressEnded && message === "ended")) socket.send(message);
            });
            upstream.onClose((code, reason) => socket.close({ code: suppressEnded ? 4000 : code, reason }));
        });
        const page = new URL(invite);
        page.hash = "";
        await open(first, page);
        await first.waitForFunction(() => document.querySelector('header img')?.naturalWidth > 0);
        await first.getByText("Open the complete private link from your host.").waitFor();
        assert.ok(await first.getByRole("button", { name: "Start listening" }).isDisabled());
        assert.ok(await first.getByRole("slider", { name: /Volume/ }).isHidden());
        console.log("PASS Browser without an invite cannot listen");

        await open(first, invite);
        await first.getByRole("button", { name: "Start listening" }).click();
        assert.equal(await first.evaluate(() => window.lastListenerSocket), undefined);
        await join(first, "Wrong password for test");
        await first.getByText("The password or listening link is incorrect.").waitFor({ timeout: 15000 })
            .catch(async error => { throw new Error("Wrong password status: " + await first.locator("#status").textContent(), { cause: error }); });
        assert.equal(await first.evaluate(() => window.stereoHits), 0);
        console.log("PASS Link alone and wrong password receive no audio");

        page.hash = "0".repeat(64);
        await open(first, page);
        await join(first, password);
        await first.getByText("The password or listening link is incorrect.").waitFor({ timeout: 15000 });
        assert.equal(await first.evaluate(() => window.stereoHits), 0);
        console.log("PASS Browser with the wrong invite receives no audio");

        const second = await isolated.newPage();
        await second.setViewportSize({ width: 375, height: 700 });
        const valid = [first, second];
        await Promise.all(valid.map(async listener => {
            await open(listener, invite);
            await join(listener, password);
            await listener.getByText("Listening live.").waitFor({ timeout: 18000 });
            await listener.waitForFunction(() => window.stereoHits >= 4, null, { timeout: 18000 });
        }));
        assert.ok(await second.evaluate(() => document.documentElement.scrollWidth <= innerWidth),
            "The listener UI should fit a phone-width viewport.");
        console.log("PASS Two browser listeners schedule the expected left and right audio from the actual listener page");
        const volume = first.getByRole("slider", { name: /Volume/ });
        if (process.env.SOUND_RELAY_TEST_STOP_ONLY === "1") {
            suppressEnded = true;
            await verifyStop();
            return;
        }
        const mute = first.getByRole("button", { name: "Mute" });
        await volume.press("Home");
        for (let step = 0; step < 4; step++) await volume.press("PageUp");
        assert.equal(await volume.inputValue(), "40");
        await first.waitForFunction(() => Math.abs(window.outputGain.value - 0.4) < 0.01);
        await mute.press("Space");
        assert.equal(await mute.getAttribute("aria-pressed"), "true");
        await first.waitForFunction(() => window.outputGain.value < 0.01);
        assert.equal(await second.evaluate(() => window.outputGain.value), 1);
        await first.getByText("Connection details", { exact: true }).click();
        assert.equal(await first.locator("#audio-format").textContent(), "Stereo Opus");
        assert.match(await first.locator("#first-audio").textContent(), /\d+ ms/);
        const before = await first.evaluate(() => window.stereoHits);
        const interruption = { code: 4000, reason: "Test connection interruption" };
        // The browser should see the drop immediately, even if a provider delays a close handshake.
        await Promise.all([route.close(interruption), upstream.close(interruption)]);
        await first.getByText("Connection interrupted. Reconnecting…").waitFor({ timeout: 5000 });
        await first.getByText("Listening live.").waitFor({ timeout: 14000 });
        await first.waitForFunction(count => window.stereoHits >= count + 4, before, { timeout: 8000 });
        assert.equal(first.url(), invite.href, "Reconnect must preserve the original listening link.");
        assert.equal(await mute.getAttribute("aria-pressed"), "true");
        assert.equal(await volume.inputValue(), "40");
        await first.waitForFunction(() => window.outputGain.value < 0.01);
        await mute.press("Space");
        await first.waitForFunction(() => Math.abs(window.outputGain.value - 0.4) < 0.01);
        assert.match(await first.locator("#last-recovery").textContent(), /\d+ ms/);
        console.log("PASS Keyboard volume and mute apply to one listener and survive reconnect; connection details update");
        console.log("PASS The same listening link automatically reconnects and resumes stereo audio");

        stall = true;
        const unaffectedBefore = await second.evaluate(() => window.stereoHits);
        const stalledSocket = await first.evaluateHandle(() => window.lastListenerSocket);
        assert.equal(await stalledSocket.evaluate(socket => socket.readyState), 1);
        await first.getByText("Connection interrupted. Reconnecting…").waitFor({ timeout: 20000 });
        assert.notEqual(await stalledSocket.evaluate(socket => socket.readyState), 1, "The browser should replace a stalled socket.");
        await stalledSocket.dispose();
        const retryUntil = Date.now() + 14000;
        while (blockedAttempts < 4 && Date.now() < retryUntil) await new Promise(resolve => setTimeout(resolve, 100));
        assert.ok(blockedAttempts >= 4, "The browser should keep trying through a longer interruption.");
        await first.getByText("Connection interrupted. Reconnecting…").waitFor();
        await second.getByText("Listening live.").waitFor();
        assert.ok(await second.evaluate(previous => window.stereoHits > previous + 4, unaffectedBefore));
        const beforeRecovery = await first.evaluate(() => window.stereoHits);
        stall = false;
        await first.getByText("Listening live.").waitFor({ timeout: 16000 });
        await first.waitForFunction(count => window.stereoHits >= count + 4, beforeRecovery, { timeout: 8000 });
        assert.equal(first.url(), invite.href);
        const stats = await first.evaluate(() => window.soundRelayDiagnostics());
        assert.equal(stats.codec, "opus");
        assert.ok(stats.timeToAudioMs > 0 && stats.reconnectMs > 0);
        console.log(`PASS Browser audio metrics reported first sound in ${stats.timeToAudioMs} ms and recovery in ${stats.reconnectMs} ms`);
        console.log("PASS A silent network black hole recovers on the same link while the other listener keeps playing");
        if (tab) {
            for (const listener of valid) assert.equal(await listener.evaluate(() => window.otherHits), 0);
            console.log("PASS Neither listener received audio from the second, unselected browser tab");
        }
        suppressEnded = localTls;
        await verifyStop();

        async function verifyStop() {
            console.log("BROWSER READY");
            await Promise.all(valid.map(listener => listener.getByText("Sharing ended.").waitFor({ timeout: 32000 })));
            assert.ok(await volume.isHidden());
            console.log("PASS Ending the share disconnects both browser listeners");
            if (suppressEnded) console.log("PASS HTTPS session status confirms the stop when the final WebSocket message is lost");
            await join(first, password);
            await first.getByText(/Couldn’t connect|Sharing ended\./).waitFor({ timeout: 25000 });
            console.log("PASS An ended link cannot reconnect to the old session");
        }
    } finally {
        await browser.close();
    }
}

async function join(page, value) {
    await page.getByLabel("Listening password").fill(value);
    await page.getByRole("button", { name: "Start listening" }).click();
}

async function open(page, url) {
    const maxAttempts = url.protocol === "https:" ? 5 : 1;
    for (let attempt = 0; attempt < maxAttempts; attempt++) {
        try {
            if (new URL(page.url()).origin === url.origin && new URL(page.url()).pathname === url.pathname &&
                new URL(page.url()).hash !== url.hash) await page.goto("about:blank");
            const loaded = await page.goto(url.href, { waitUntil: "domcontentloaded", timeout: 8000 });
            assert.ok(loaded?.ok() || loaded === null, "Could not load the listener page.");
            await page.getByRole("heading", { name: "Listen live" }).waitFor({ timeout: 2500 });
            return;
        } catch (error) {
            if (attempt + 1 === maxAttempts) throw error;
            await new Promise(resolve => setTimeout(resolve, 500));
        }
    }
}

main().catch(error => {
    console.error(String(error.stack || error).replace(/#[a-f0-9]{64}/gi, "#[redacted]"));
    process.exitCode = 1;
});
