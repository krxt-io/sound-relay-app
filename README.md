# Sound Relay

Sound Relay shares the audio playing on your Windows PC with additional Bluetooth, wired, or USB playback devices. The portable build is for 64-bit Windows 11 and includes the .NET runtime.

## Use the app

1. Extract the Windows ZIP and open `SoundRelay.exe`.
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

## Run the tests

```powershell
dotnet run --project SoundRelay.Tests -c Release
dotnet run --project SoundRelay.Tests -c Release -- --devices
dotnet run --project SoundRelay.Tests -c Release -- --audio
```

The first command runs buffer and desktop UI Automation checks using simulated audio devices. It exercises source and destination selection, device removal and reconnection, default-output changes, startup and playback errors, and closing during startup. Run it in an interactive Windows desktop session.

The hardware suite requires at least two active playback devices and plays a quiet stereo test signal through them. It verifies the signal at each destination through WASAPI loopback, checks that stopping clears the additional outputs while the original audio continues, and uses the source picker to test a non-default source. It leaves Windows playback defaults and volumes as they were.

After publishing, run the smoke test to check that the portable executable starts and responds to Windows UI Automation.

```powershell
.\SoundRelay.Tests\Test-PublishedApp.ps1 -Executable .\publish\SoundRelay.exe
```

To verify a specific combination of two sets of Bluetooth earbuds plus a wired pair, connect all three before running the hardware suite. For a final physical check, listen on each device while a track plays. Endpoint tests measure the Windows audio signal. Listening checks the hardware after that signal leaves Windows.

## How it works

The WPF app reads active playback devices from Windows Core Audio and captures the selected playback endpoint using [WASAPI loopback](https://learn.microsoft.com/en-us/windows/win32/coreaudio/loopback-recording). Each selected output has its own short audio buffer to account for differences in device clocks. Audio samples stay in memory during the session.
