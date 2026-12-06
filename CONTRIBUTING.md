# Contributing to Sound Relay

Use the .NET 10 SDK on Windows. Keep changes focused and describe the behavior you changed and the checks you ran in your pull request.

## Automated checks

```powershell
./eng/Check.ps1
```

GitHub Actions runs this command on pushes to `main` and on pull requests targeting `main`. It checks tracked files for common secret patterns, audits NuGet dependencies, builds the solution, and runs the audio buffer and internet protocol tests.

## Desktop and hardware tests

```powershell
dotnet run --project SoundRelay.Tests -c Release
dotnet run --project SoundRelay.Tests -c Release -- --devices
dotnet run --project SoundRelay.Tests -c Release -- --audio
```

Run these in an interactive Windows desktop session. The first command exercises the desktop interface with simulated playback devices. The hardware test needs two or more active playback endpoints and plays a quiet stereo signal.

## Browser tests

Install Node.js, Chrome, and Playwright Core. Set `SOUND_RELAY_CHROME` if Chrome is installed in a different location. Set `SOUND_RELAY_TUNNEL_EXE` to the absolute path of the verified Cloudflare helper for the public test. The helper version and SHA-256 are recorded in [the release dependency script](https://github.com/krxt-io/sound-relay-app/blob/main/eng/Add-ReleaseDependencies.ps1).

```powershell
npm install --prefix SoundRelay.Tests --no-save playwright-core@1.65.2
dotnet run --project SoundRelay.Tests -c Release -- --internet-browser
dotnet run --project SoundRelay.Tests -c Release -- --internet-public
```

The local browser test verifies real Windows audio capture. The public test sends synthetic stereo audio to two listeners through the public tunnel and checks startup, invite rejection, recovery from a disconnected or stalled listener, and session expiry.

## Packaging

Run the release script from a clean checkout. Substitute the version declared in `SoundRelay.csproj` if it has changed.

```powershell
./eng/Release.ps1 -Tag v1.2.0
./SoundRelay.Tests/Test-PublishedApp.ps1 -Executable ./artifacts-staging/SoundRelay.exe
```

Pushing a matching version tag for a commit on `main` triggers the release workflow. It publishes a portable Windows ZIP and its SHA-256 checksum.
