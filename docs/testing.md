# Testing Sound Relay

The [contribution guide](../CONTRIBUTING.md) lists commands for the desktop UI, browser playback, public-provider smoke tests, and hosted relay. The Windows CI workflow runs audio and protocol checks, a JavaScript playback test, and the hosted relay with a headless Chrome listener. The tagged release workflow smoke-tests the packaged Windows executable and produces SHA-256 checksums for the Windows and relay ZIPs.

## Linux desktop

On Linux x64, set up Chromium, Node.js 20 or later, Playwright Core, Xvfb, `xdotool`, `xclip`, and a working PulseAudio or PipeWire playback sink. Point `SOUND_RELAY_PLAYWRIGHT` at Playwright Core if it is outside the source tree. The test creates synthetic audio in two tabs, then drives the Linux window and the actual browser listener.

```bash
xvfb-run -a -s '-screen 0 1280x900x24' node SoundRelay.Tests/LinuxDesktopChecks.cjs /path/to/SoundRelay
```

Use a Cloudflare Quick Tunnel for a public test. For an isolated hosted test, configure the publisher with a loopback HTTPS relay and a test publishing token. Set `SOUND_RELAY_TEST_LOCAL_TLS=1` and `SOUND_RELAY_TEST_LOCAL_PIN` to the base64 SHA-256 digest of the test certificate's public key in DER SubjectPublicKeyInfo format. Trust the certificate in the desktop process as well.

Set `SOUND_RELAY_TEST_SYSTEM_AUDIO=1` to exercise capture from the Linux playback source. For local mirroring, create PulseAudio virtual sinks named `fixture`, `output_a`, and `output_b`, with `fixture` as the default, and run `LinuxMirroringChecks.cjs` under Xvfb with the same executable argument. It verifies stereo samples at both additional outputs and confirms that stopping removes the routes.

## Hardware coverage

- **Built-in Windows speakers to Chrome.** Tested on Windows using the Realtek playback endpoint and WASAPI loopback. The Chrome listener received both stereo channels.
- **Wired output plus Bluetooth earbuds.** Needs verification on a PC where Windows exposes both outputs separately.
- **Two Bluetooth outputs.** Needs verification on a PC that can keep both outputs connected separately.

Start with `dotnet run --project SoundRelay.Tests -c Release -- --devices`. With two active outputs, run `dotnet run --project SoundRelay.Tests -c Release -- --audio`. Record Windows version, device models, the direction of playback, whether audio reached both outputs, and whether stopping the route left the original audio playing. Use the same source to compare audible delay between devices.

## Performance checks

Run the [relay load checks](relay-setup.md#scale-out-rooms-or-run-a-large-broadcast) one at a time with the .NET 10 SDK. They report initial join and reconnect latency, missing frames during reconnect, payload throughput, average relay CPU use in logical cores, and peak relay process working set. The harness sends synthetic 400-byte frames every 20 ms and runs publishers and listeners on the same machine. Run a separate HTTPS test with clients on another network before using a result to size a public deployment.

For browser playback, record time to first audio and recovery after a controlled interruption using **Connection details**. Compare results for a local hosted relay and the public provider you actually use. Note the provider, browser, network, host hardware, and whether the interruption was a closed socket or an otherwise silent connection.
