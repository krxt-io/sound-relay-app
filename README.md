# Sound Relay

Play audio through several connected devices, or share it privately with people listening in their browser. Sound Relay runs on Windows and Linux.

[Windows and relay downloads](https://github.com/krxt-io/sound-relay-app/releases/latest) · [Linux downloads](https://github.com/krxt-io/sound-relay-app/releases/tag/linux-v1.4.6) · [Quick start](#quick-start) · [Troubleshooting](docs/troubleshooting.md) · [Changelog](CHANGELOG.md)

![Sound Relay on Windows with Browser tab selected, showing audio quality and listening password controls](docs/sound-relay-windows.png)

## Quick start

The [Linux x64 desktop app](docs/linux.md) shares browser-tab or system audio online and plays audio on multiple local outputs.

On **64-bit Windows 11**, [download the Windows ZIP](https://github.com/krxt-io/sound-relay-app/releases/latest), extract the whole archive, and open `SoundRelay.exe`. The ZIP includes the .NET runtime and connection helper. Keep the helper alongside the app.

- **On this PC.** Pair your Bluetooth devices or plug in your wired headphones. Choose an audio source and at least one additional Windows playback output, then select **Start sharing**. [See the device picker](docs/sound-relay-local.png)
- **Share online.** Choose **Playback device** for all audio on one output or **Browser tab** for one Chrome or Edge tab. Start sharing. In tab mode, select the tab, include its audio, and leave the Sound Relay capture page open.
- **Invite someone.** Send the listening link and password separately. The listener opens the link in a current browser and enters the password. The browser player has its own volume and mute controls. Stopping the share or closing the captured tab ends playback for everyone.

## Install, update, and remove

The Windows ZIP is portable. To update, close Sound Relay, extract the new ZIP into a new folder, and launch the new executable. Update any shortcuts you created. To remove it, close Sound Relay and delete the extracted folder and any shortcuts you created.

Release downloads include a SHA-256 checksum. Run `Get-FileHash -Algorithm SHA256 -LiteralPath .\YourDownloadedFile.zip` and compare the result with the checksum file for that exact ZIP.

## Sharing options

- **Local playback.** Each listening device needs a separate active entry in Windows Sound. A built-in headphone jack may appear as **Speakers**. Wired and Bluetooth outputs can have different delays.
- **Temporary online links.** Sound Relay tries Cloudflare Quick Tunnels, then localhost.run if Windows OpenSSH is available. Direct shares allow up to eight listeners. Keep the host PC online. If the tunnel ends, start a new share and send the new link and password. [Cloudflare Quick Tunnels](https://developers.cloudflare.com/tunnel/get-started/quick-tunnels/) · [localhost.run documentation](https://localhost.run/docs)
- **Hosted relay.** Run a relay behind a stable HTTPS address to support more rooms or a larger broadcast. Hosted browser playback requires Opus support through WebCodecs and AudioWorklet. [Relay setup and capacity](docs/relay-setup.md)

**Automatic** audio quality targets 160 kbps stereo Opus on the main route and 96 kbps on the backup. **Music** targets 192 kbps. **Low bandwidth** targets 80 kbps. Actual traffic varies with the audio and includes encryption and network overhead. **Connection details** in the browser shows the format, time to first audio, and last recovery time.

## How it works

Sound Relay uses Windows audio loopback to capture a playback device. For tab sharing, Chrome or Edge sends the selected tab’s audio to the desktop app over a local connection. Local outputs use individual buffers to compensate for clock drift. Online audio is encrypted with AES-GCM. A password and per-session salt derive separate values for audio encryption and listener authentication. Compatible browsers receive a shared stereo Opus encode and use an AudioWorklet to smooth playback. Direct shares also support stereo PCM or μ-law for browser compatibility. [Windows audio loopback](https://learn.microsoft.com/en-us/windows/win32/coreaudio/loopback-recording)

## Build and test

Use the .NET 10 SDK on Windows.

```powershell
dotnet build SoundRelay.slnx -c Release
dotnet run --project SoundRelay -c Release
```

[Your first contribution](docs/first-contribution.md) · [Development and tests](CONTRIBUTING.md) · [Support](SUPPORT.md) · [Report a security issue](SECURITY.md)

Sound Relay is available under the [MIT license](LICENSE). Bundled dependencies retain their own notices.
