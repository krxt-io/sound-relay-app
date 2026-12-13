# Contributing to Sound Relay

Use the .NET 10 SDK on Windows. Keep changes focused and describe the behavior you changed and the checks you ran in your pull request.

[First contribution and starter tasks](docs/first-contribution.md) · [Code of conduct](CODE_OF_CONDUCT.md) · [Hardware and performance testing](docs/testing.md)

## Development tools

Google Antigravity is an optional development editor for contributors who meet Google's eligibility requirements. The project builds and runs with the .NET SDK and supports any editor. [Google Antigravity eligibility](https://antigravity.google/docs/faq/)

## Automated checks

```powershell
./eng/Check.ps1
```

GitHub Actions runs this command on pushes to `main` and on pull requests targeting `main`. It checks tracked files for common secret patterns, audits NuGet dependencies, builds the solution, and runs the audio buffer and internet protocol tests. The workflow also runs the JavaScript playback checks and the local hosted relay check in headless Chrome.

## Desktop and hardware tests

```powershell
dotnet run --project SoundRelay.Tests -c Release
dotnet run --project SoundRelay.Tests -c Release -- --devices
dotnet run --project SoundRelay.Tests -c Release -- --audio
```

Run these in an interactive Windows desktop session. The first command exercises the desktop interface with simulated playback devices. The hardware test needs two or more active playback endpoints and plays a quiet stereo signal.

## Browser tests

Run `node SoundRelay.Tests/PlaybackChecks.cjs` to check playback timing, sample continuity and stereo balance with synthetic data.

Install Node.js, Chrome, and Playwright Core. Set `SOUND_RELAY_CHROME` if Chrome is installed in a different location. Set `SOUND_RELAY_TUNNEL_EXE` to the absolute path of the verified Cloudflare helper for the public test. The helper version and SHA-256 are recorded in [the release dependency script](https://github.com/krxt-io/sound-relay-app/blob/main/eng/Add-ReleaseDependencies.ps1).

```powershell
npm install --prefix SoundRelay.Tests --no-save --no-package-lock --ignore-scripts playwright-core@1.65.2
dotnet run --project SoundRelay.Tests -c Release -- --internet-browser
dotnet run --project SoundRelay.Tests -c Release -- --internet-public
dotnet run --project SoundRelay.Tests -c Release -- --internet-tab
```

The local browser test verifies real Windows audio capture. Both public tests check password enforcement, reconnects, and session expiry. The tab test uses Chrome's native capture with two tabs playing different stereo signals to check isolation and automatic stop when the captured tab closes.

Run the public smoke test separately for each provider by setting `SOUND_RELAY_PROVIDER` to `cloudflare` or `backup` before running `--internet-public`. Remove that environment variable to return to automatic fallback.

Build the solution, then run the local hosted-relay test. It uses a temporary HTTPS certificate and verifies publisher authorization, listener capacity, Opus playback, and session revocation. Add `--soak` for a one-minute test with eight listeners.

```powershell
$env:SOUND_RELAY_TEST_RELAY_DLL = (Resolve-Path ./SoundRelay.Server/bin/Release/net10.0/SoundRelay.Server.dll).Path
dotnet run --project SoundRelay.Tests -c Release -- --hosted --soak
dotnet run --project SoundRelay.Tests -c Release -- --hosted --tab
```

The hosted tab check runs Chrome's native picker with a local HTTPS relay. It closes the selected tab while two browsers are listening and deliberately drops the final WebSocket notification in one of them. See the [relay setup guide](docs/relay-setup.md) for local load-test commands.

To smoke-test a self-hosted deployment, set `SOUND_RELAY_HOSTED_URL` and supply the publisher token in `SOUND_RELAY_HOSTED_TOKEN`, then run `dotnet run --project SoundRelay.Tests -c Release -- --hosted-proxy`. This checks HTTPS health, WebSocket forwarding, Opus packets, and link revocation. For a local test with a private CA, set `SOUND_RELAY_TEST_CA` to its PEM certificate. The test still verifies the hostname.

## Packaging

Run the release script with empty output folders. Use the version declared in `SoundRelay/SoundRelay.csproj` and `SoundRelay.Server/SoundRelay.Server.csproj`.

```powershell
./eng/Release.ps1 -Tag v1.4.4
./SoundRelay.Tests/Test-PublishedApp.ps1 -Executable ./artifacts-staging/SoundRelay.exe
```

The release workflow runs the checks and smoke-tests the packaged Windows app before publishing the Windows ZIP and the framework-dependent relay ZIP with SHA-256 checksums. Both ZIP names use the version tag, which identifies the source commit. The relay requires the .NET 10 ASP.NET Core runtime.
