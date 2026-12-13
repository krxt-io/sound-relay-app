# Sound Relay on Linux

Sound Relay for Linux x64 shares audio from a selected browser tab or playback source over the internet. **On this PC** mirrors the selected source to additional wired or Bluetooth outputs. The app runs on a 64-bit x86 glibc desktop with X11 or XWayland.

## Open the app

Download the [Linux release](https://github.com/krxt-io/sound-relay-app/releases/tag/linux-v1.4.6) and run its shell installer with `sh Sound-Relay-v1.4.6-Linux-x64-install.sh`. It verifies its embedded archive and installs the app for your current account. Launch it with `~/.local/bin/sound-relay`. You can also extract the portable archive and run `./SoundRelay` from that directory. Both include the .NET runtime.

Browser sharing uses Chrome, Chromium, or Edge. System capture and local playback use `pactl`, `parec`, and `pacat` with PulseAudio or PipeWire's PulseAudio compatibility server. On Debian and Ubuntu these commands are provided by `pulseaudio-utils`.

## Download with a Linux package manager

Run this once to add the public signed repository.

```sh
curl -fsSLo sound-relay-repo.sh https://krxt-io.github.io/sound-relay-app/packages/setup.sh
sudo sh sound-relay-repo.sh
```

Then run the command for your distribution.

- Debian and Ubuntu — `apt download sound-relay`
- Fedora — `dnf download sound_relay`
- Arch Linux — `sudo pacman -Sw sound-relay`

The repositories serve x86_64 packages. If you configured an earlier temporary repository, rerun the setup to switch to the GitHub Pages address.

For a temporary online link, [install cloudflared](https://developers.cloudflare.com/tunnel/downloads/) and make sure it is on your `PATH`. Sound Relay can also try its OpenSSH backup when the `ssh` client is installed. These temporary providers are free and can impose limits. You can also use a [hosted relay](relay-setup.md) by launching with `SOUND_RELAY_HOSTED_URL` and your private `SOUND_RELAY_HOSTED_TOKEN` set.

## Share a tab

1. Open the tab that is playing audio. In Sound Relay, select **Start sharing**.
2. In the capture page, select **Choose tab**. Pick the tab, enable tab audio, and confirm.
3. Return to the desktop window. Copy the listening link and send the password separately. Listeners open the HTTPS link in their own browser.
4. Keep the capture page open. Select **Stop sharing** to close the session.

The host's browser capture page runs on loopback because it connects to the desktop app. The listening link uses the tunnel or hosted relay and can open on another network.

## Share system audio or play on several devices

In the mode menu, choose **System audio online** to generate a listening link for a playback device. Choose **On this PC** to mirror the selected source and keep playback local. Pair or plug in the additional devices, select them in the list, and start playback. Bluetooth buffering can create audible delay differences between devices.

## Build locally

From the repository root with the .NET 10 SDK, run:

```bash
dotnet publish SoundRelay.Desktop -c Release -r linux-x64 --self-contained true -o publish/linux-x64
./publish/linux-x64/SoundRelay
```

Run `pwsh ./eng/Package-Linux.ps1` to build the portable archive, self-contained installer, and SHA-256 checksums.
