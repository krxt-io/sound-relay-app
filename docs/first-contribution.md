# Your first Sound Relay contribution

Install the .NET 10 SDK on Windows, clone your own fork, and run `pwsh -File ./eng/Check.ps1` from its root. Start the app with `dotnet run --project SoundRelay -c Release --no-build`. See the [contribution guide](../CONTRIBUTING.md) for browser, hardware, and relay tests.

- `SoundRelay/` contains the Windows desktop UI, WASAPI capture, and the browser tab capture page.
- `SoundRelay/Listener/` contains the browser player used for both direct and hosted shares.
- `SoundRelay.Server/` forwards encrypted packets from the publisher to listeners. `deploy/` contains its Docker Compose deployment.
- `SoundRelay.Tests/` contains the audio, UI, browser, and relay checks.

## Starter tasks

1. **Check keyboard navigation in the desktop app.** Start in `SoundRelay/MainWindow.xaml`. Trace keyboard focus through **On this PC**, **Share online**, the browser-tab option, and **Start online sharing**. Fix any skipped or unlabeled controls and report the sequence you tested.
2. **Document a Bluetooth or wired-device combination.** Add a verified device type and result to the [hardware test guide](testing.md#hardware-coverage). Record how Windows lists the outputs and whether audio reaches both. Include the Windows version and device models.
3. **Add a Play test tone button.** Use the audio layer in `SoundRelay/AudioSystem.cs` to play a short, quiet signal on a selected output. Follow the synthetic tone used in `SoundRelay.Tests/HardwareChecks.cs` and verify playback stops when the app closes.

Keep the change small and include the test result in your pull request. [Code of conduct](../CODE_OF_CONDUCT.md)
