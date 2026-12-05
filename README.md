<h1><img src="Branding/Sound-Relay-Icon.svg" alt="" width="38" height="38"> Sound Relay</h1>

Sound Relay shares the audio playing on your Windows PC with a person listening over the internet or with additional playback devices on your PC. The portable build is for 64-bit Windows 11 and includes the .NET runtime and Cloudflare connection helper.

## Share over the internet

1. Open **Sound Relay** and select **Share online**.
2. Choose the Windows playback device you want to share under **Audio source**. **Windows default** is usually the right choice.
3. Click **Start online sharing**. When the link appears, click **Copy link** and send the full link privately to the listener.
4. The listener opens the link in a current browser and clicks **Start listening**. Play the audio you want them to hear.
5. Click **Stop sharing** or close Sound Relay to end the stream and expire the link.

The browser listener needs only the link. Keep it private because anyone who has the whole link can listen while the share is active. The app shares the sound playing on the selected Windows output, including other apps or alerts sent to that output. A new session generates a new link. The app encrypts audio packets before sending them through Cloudflare and keeps session audio in memory.

The temporary link uses [Cloudflare Quick Tunnels](https://developers.cloudflare.com/tunnel/get-started/quick-tunnels/). Your PC needs to remain online, and the service provides temporary links without an uptime guarantee. A typical stereo stream uses about 1.54 Mbps of upload per listener before network overhead.

## Share with devices on your PC

1. Open Sound Relay and select **On this PC**. For the ZIP download, extract the entire archive and open `SoundRelay.exe`.
2. Pair and connect each set of earbuds in Windows Bluetooth settings, and plug in your wired earphones.
3. Choose an **Audio source**. **Windows default** copies what plays on the default Windows output. Choose a specific device to keep it as your source even if the Windows default changes. Use **Windows Sound → Volume mixer** or your player's output settings to send audio to that device.
4. Select one or more devices under **Additional outputs** and click **Start sharing**. The source continues playing and Sound Relay copies its audio to each destination.
5. Click **Stop sharing** to change the source or destinations. If an active device disconnects, review the device list before starting again.

An analog headphone jack may use the same Windows output as the built-in speakers and appear as **Speakers (Realtek Audio)**. Every extra output needs a separate active playback entry in Windows. The PC and Bluetooth adapter determine how many sets of earbuds can stay connected at the same time. Device and Bluetooth latency can make outputs audible at slightly different times.

## Build from source

Use the .NET 10 SDK on Windows.

```powershell
dotnet build SoundRelay.slnx -c Release
dotnet run --project SoundRelay -c Release
```

Build the portable Windows x64 executable with the runtime bundled.

```powershell
dotnet publish SoundRelay -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -o publish
```

For online sharing from a source build, download the Windows x64 executable from the [Cloudflare release](https://github.com/cloudflare/cloudflared/releases/tag/2026.11.2), verify its published SHA-256, and put it beside Sound Relay as `cloudflared.exe` or set `SOUND_RELAY_TUNNEL_EXE` to its absolute path. The Windows ZIP already includes it.

## Run the tests

```powershell
dotnet run --project SoundRelay.Tests -c Release
dotnet run --project SoundRelay.Tests -c Release -- --devices
dotnet run --project SoundRelay.Tests -c Release -- --audio
```

The first command runs buffer, desktop UI Automation, and internet protocol checks. It exercises source and destination selection, device removal and reconnection, default-output changes, startup and playback errors, closing during startup, invite rejection, encrypted stereo delivery to multiple listeners, and link expiration. Run it in an interactive Windows desktop session.

The hardware suite requires at least two active playback devices and plays a quiet stereo test signal through them. It verifies the signal at each destination through WASAPI loopback, checks that stopping clears the additional outputs while the original audio continues, and uses the source picker to test a non-default source. It leaves Windows playback defaults and volumes as they were.

After publishing, run the smoke test to check that the portable executable starts and responds to Windows UI Automation.

```powershell
.\SoundRelay.Tests\Test-PublishedApp.ps1 -Executable .\publish\SoundRelay.exe
```

To verify a specific combination of two sets of Bluetooth earbuds plus a wired pair, connect all three before running the hardware suite. For a final physical check, listen on each device while a track plays. Endpoint tests measure the Windows audio signal. Listening checks the hardware after that signal leaves Windows.

For browser end-to-end tests, install Node.js, Chrome, and Playwright Core. Set `SOUND_RELAY_CHROME` if the browser executable is in a different location. The public test also needs the Cloudflare connection helper described above.

```powershell
npm install --prefix SoundRelay.Tests --no-save playwright-core@1.65.2
dotnet run --project SoundRelay.Tests -c Release -- --internet-browser
dotnet run --project SoundRelay.Tests -c Release -- --internet-public
```

The first browser test uses a quiet tone and real Windows playback capture through a local listener. The public test starts and stops sharing through the desktop interface, uses a synthetic audio source, and verifies playback and disconnects in two Chrome listeners across a public HTTPS tunnel.

## How it works

The WPF app reads active playback devices from Windows Core Audio and captures the selected playback endpoint using [WASAPI loopback](https://learn.microsoft.com/en-us/windows/win32/coreaudio/loopback-recording). Local outputs have independent buffers. Online sharing converts the same stereo source to 16-bit PCM, encrypts each packet with AES-GCM, and serves authenticated WebSocket listeners from a loopback-only ASP.NET Core server. The browser decrypts and schedules packets with Web Audio.
