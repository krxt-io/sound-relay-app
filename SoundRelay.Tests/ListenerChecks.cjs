"use strict";

const assert = require("node:assert/strict");
const { execFileSync } = require("node:child_process");
const { lookup } = require("node:dns/promises");
const net = require("node:net");
const path = require("node:path");
const { chromium } = require(process.env.SOUND_RELAY_PLAYWRIGHT || "playwright-core");

async function main() {
    const invite = new URL(process.env.SOUND_RELAY_TEST_LINK);
    const options = {
        executablePath: process.env.SOUND_RELAY_CHROME ||
            path.join(process.env.ProgramFiles, "Google", "Chrome", "Application", "chrome.exe"),
        headless: true,
        args: ["--mute-audio"]
    };

    if (invite.protocol === "https:") {
        assert.match(invite.hostname, /^[a-z0-9-]+\.trycloudflare\.com$/);
        try {
            await lookup(invite.hostname);
        } catch {
            const query = new URL("https://1.1.1.1/dns-query");
            query.searchParams.set("name", invite.hostname);
            query.searchParams.set("type", "A");
            const text = execFileSync("curl.exe", ["-fsS", "--max-time", "8", "-H", "accept: application/dns-json", query.href], { encoding: "utf8" });
            const records = JSON.parse(text);
            const address = records.Answer?.find(record => record.type === 1 && net.isIPv4(record.data))?.data;
            assert.ok(address, "The public tunnel hostname must have a public DNS answer.");
            options.args.push("--host-resolver-rules=MAP " + invite.hostname + " " + address);
            console.log("Using the public DNS answer in this test browser only.");
        }
    }

    const browser = await chromium.launch(options);
    try {
        const isolated = await browser.newContext();
        await isolated.addInitScript(() => {
            const original = AudioBufferSourceNode.prototype.start;
            window.WebSocket = new Proxy(window.WebSocket, {
                construct(target, args) {
                    const socket = Reflect.construct(target, args);
                    window.lastListenerSocket = socket;
                    return socket;
                }
            });
            window.stereoHits = 0;
            AudioBufferSourceNode.prototype.start = function (...args) {
                function hasTone(data, frequency) {
                    const c = 2 * Math.cos(2 * Math.PI * frequency / 48000);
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
                const data = this.buffer;
                if (data?.numberOfChannels === 2 && this.context.state === "running" &&
                    hasTone(data.getChannelData(0), 1301) && hasTone(data.getChannelData(1), 1979)) window.stereoHits++;
                return original.apply(this, args);
            };
        });

        const first = await isolated.newPage();
        let stall = false;
        let blockedAttempts = 0;
        await first.routeWebSocket("**/stream", socket => {
            if (stall) {
                blockedAttempts++;
                socket.close({ code: 4000, reason: "Test network outage" });
                return;
            }
            socket.connectToServer().onMessage(message => {
                if (!stall) socket.send(message);
            });
        });
        const page = new URL(invite);
        page.hash = "";
        await open(first, page);
        await first.waitForFunction(() => document.querySelector('header img')?.naturalWidth > 0);
        await first.getByText("Open the complete private link from your host.").waitFor();
        assert.ok(await first.getByRole("button", { name: "Start listening" }).isDisabled());
        console.log("PASS Browser without an invite cannot listen");

        page.hash = "0".repeat(64);
        await open(first, page);
        await first.getByRole("button", { name: "Start listening" }).click();
        await first.getByText("This listening link is invalid or has expired.").waitFor({ timeout: 15000 });
        assert.equal(await first.evaluate(() => window.stereoHits), 0);
        console.log("PASS Browser with the wrong invite receives no audio");

        const second = await isolated.newPage();
        await second.setViewportSize({ width: 375, height: 700 });
        const valid = [first, second];
        await Promise.all(valid.map(async listener => {
            await open(listener, invite);
            await listener.getByRole("button", { name: "Start listening" }).click();
            await listener.getByText("Listening live.").waitFor({ timeout: 18000 });
            await listener.waitForFunction(() => window.stereoHits >= 4, null, { timeout: 18000 });
        }));
        assert.ok(await second.evaluate(() => document.documentElement.scrollWidth <= innerWidth),
            "The listener UI should fit a phone-width viewport.");
        console.log("PASS Two browser listeners schedule the expected left and right audio from the actual listener page");
        const before = await first.evaluate(() => {
            window.lastListenerSocket.close(4000, "Test connection interruption");
            return window.stereoHits;
        });
        await first.getByText("Connection interrupted. Reconnecting…").waitFor({ timeout: 5000 });
        await first.getByText("Listening live.").waitFor({ timeout: 14000 });
        await first.waitForFunction(count => window.stereoHits >= count + 4, before, { timeout: 8000 });
        assert.equal(first.url(), invite.href, "Reconnect must preserve the original listening link.");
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
        console.log("PASS A silent network black hole recovers on the same link while the other listener keeps playing");
        console.log("BROWSER READY");
        await Promise.all(valid.map(listener => listener.getByText("Sharing ended.").waitFor({ timeout: 20000 })));
        console.log("PASS Ending the share disconnects both browser listeners");
        await first.getByRole("button", { name: "Start listening" }).click();
        await first.getByText(/Couldn’t connect/).waitFor({ timeout: 25000 });
        console.log("PASS An ended link cannot reconnect to the old session");
    } finally {
        await browser.close();
    }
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
