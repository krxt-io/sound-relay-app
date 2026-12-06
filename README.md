<h1><img src="Branding/Sound-Relay-Icon.svg" alt="" width="38" height="38"> Sound Relay</h1>

Share your Windows PC audio with a remote listener in their browser, or play it through several connected devices at once.

[Download for Windows](https://github.com/krxt-io/sound-relay-app/releases/latest) · [Contributing](CONTRIBUTING.md) · [Report a security issue](SECURITY.md)

![Sound Relay on Windows, with Share online selected and the default playback device chosen](docs/sound-relay-windows.png)

## Get started

Download the Windows x64 ZIP from [Releases](https://github.com/krxt-io/sound-relay-app/releases/latest), extract the whole archive, and open `SoundRelay.exe`. The ZIP includes the .NET runtime and the connection helper. Sound Relay is built for 64-bit Windows 11.

### Share online

1. Select **Share online** and choose an **Audio source**. **Windows default** uses your current default playback device.
2. Click **Start online sharing**, then **Copy link**. Send the full link privately to the listener.
3. They open it in a current browser and click **Start listening**. Click **Stop sharing** to expire the link and disconnect listeners.

Sound Relay shares everything playing on the selected output, including alerts. Anyone with the full link can listen while the share is active. After losing a connection, the listener retries the same link for up to two minutes and resumes live audio when the connection returns. Temporary links use [Cloudflare Quick Tunnels](https://developers.cloudflare.com/tunnel/get-started/quick-tunnels/) and require the host PC to stay online. If the tunnel itself ends, start a new share and send the new link. Allow about 1.54 Mbps of upload per listener before network overhead.

### Share on this PC

Pair Bluetooth devices in Windows or plug in your wired headphones. Select **On this PC**, choose the source and your additional outputs, then start sharing. Each destination needs its own active Windows playback entry. The built-in headphone jack may appear under **Speakers**, and Bluetooth devices may play with different delays.

When sharing from a non-default output, route your player to it in **Windows Sound → Volume mixer**.

## Build and test

Use the .NET 10 SDK on Windows.

```powershell
dotnet build SoundRelay.slnx -c Release
dotnet run --project SoundRelay -c Release
```

See [Contributing](CONTRIBUTING.md) for CI, browser and hardware tests, and release packaging.

## How it works

The WPF app captures the selected Windows playback mix using [WASAPI loopback](https://learn.microsoft.com/en-us/windows/win32/coreaudio/loopback-recording). Local outputs each have a buffer that compensates for device clock drift. Online sharing converts stereo audio to 16-bit PCM, encrypts packets with AES-GCM, and serves authorized listeners over WebSockets. The browser decrypts and schedules playback with Web Audio.
