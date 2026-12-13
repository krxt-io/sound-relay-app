using System.Diagnostics;
using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace SoundRelay.Desktop;

public sealed partial class ShareWindow : Window
{
    private readonly LinuxAudioSystem audio = new();
    private IReadOnlyList<AudioDevice> devices = [];
    private CancellationTokenSource? session;
    private bool closeRequested;
    private bool refreshing;

    private bool BrowserTab => Mode.SelectedIndex == 0;
    private bool Online => Mode.SelectedIndex != 2;

    public ShareWindow()
    {
        InitializeComponent();
        ResetPassword();
        Mode.SelectionChanged += async (_, _) =>
        {
            UpdateMode();
            if (!BrowserTab) await RefreshDevices();
        };
        Closing += (_, args) =>
        {
            if (session is null) return;
            args.Cancel = true;
            closeRequested = true;
            session.Cancel();
        };
    }

    private void UpdateMode()
    {
        Heading.Text = BrowserTab ? "Share browser tab audio" : Online ? "Share system audio online" : "Play on multiple devices";
        Description.Text = BrowserTab ? "Pick a tab in your browser and invite someone to listen online."
            : Online ? "Share what’s playing on the selected output."
            : "Send the selected source to additional wired or Bluetooth outputs.";
        DeviceCard.IsVisible = !BrowserTab;
        OutputPicker.IsVisible = !Online;
        PasswordCard.IsVisible = LinkCard.IsVisible = Online;
        ShareButton.Content = Online ? "Start sharing" : "Start playback";
        Status.Text = BrowserTab ? "Ready to share" : "Choose a playback source.";
    }

    private async void Refresh(object? sender, RoutedEventArgs args) => await RefreshDevices();

    private async Task RefreshDevices()
    {
        if (refreshing || session is not null) return;
        string? selected = SelectedSource?.Id;
        refreshing = true;
        ShareButton.IsEnabled = RefreshButton.IsEnabled = false;
        Status.Text = "Checking playback devices…";
        try
        {
            var snapshot = await Task.Run(audio.Discover);
            devices = snapshot.Devices;
            Source.ItemsSource = devices.Select(device => device.Name).ToArray();
            var preferred = devices.FirstOrDefault(device => device.Id == selected) ?? snapshot.DefaultOutput ?? devices.FirstOrDefault();
            Source.SelectedIndex = preferred is null ? -1 : Array.IndexOf(devices.ToArray(), preferred);
            SetOutputs();
            if (!BrowserTab) Status.Text = preferred is null ? "No playback device found." : "Ready to start";
        }
        catch (Exception ex)
        {
            devices = [];
            Source.ItemsSource = null;
            SetOutputs();
            if (!BrowserTab) Status.Text = ex is InvalidOperationException ? ex.Message : "Couldn’t read Linux audio devices.";
        }
        finally
        {
            refreshing = false;
            ShareButton.IsEnabled = RefreshButton.IsEnabled = true;
        }
    }

    private AudioDevice? SelectedSource => Source.SelectedIndex < 0 ? null : devices.ElementAtOrDefault(Source.SelectedIndex);

    private void SourceChanged(object? sender, SelectionChangedEventArgs args) => SetOutputs();

    private void SetOutputs()
    {
        var source = SelectedSource;
        Outputs.ItemsSource = devices.Where(device => device.Id != source?.Id)
            .Select(device => new ListBoxItem { Content = device.Name, Tag = device }).ToArray();
    }

    private async void ToggleShare(object? sender, RoutedEventArgs args)
    {
        if (session is not null)
        {
            ShareButton.IsEnabled = false;
            Status.Text = Online ? "Stopping sharing…" : "Stopping playback…";
            session.Cancel();
            return;
        }

        bool tab = BrowserTab;
        bool online = Online;
        var source = SelectedSource;
        var outputs = Outputs.SelectedItems?.OfType<ListBoxItem>().Select(item => (AudioDevice)item.Tag!).ToArray() ?? [];
        if ((!tab && source is null) || (!online && outputs.Length == 0))
        {
            Status.Text = source is null ? "Choose a playback source." : "Choose at least one additional output.";
            return;
        }

        string password = Password.Text ?? "";
        if (online && !InternetStream.IsValidPassword(password))
        {
            Status.Text = "Use a listening password of 12 to 128 characters.";
            Password.Focus();
            return;
        }

        using var current = new CancellationTokenSource();
        session = current;
        Password.IsReadOnly = true;
        Quality.IsEnabled = Mode.IsEnabled = DeviceCard.IsEnabled = false;
        ShareButton.Content = "Cancel";
        Status.Text = tab ? "Opening the browser and connecting…" : online ? "Connecting…" : "Opening playback devices…";
        var quality = (AudioQuality)Quality.SelectedIndex;
        string finalStatus = online ? "Sharing stopped." : "Playback stopped.";
        IDisposable? running = null;
        try
        {
            void Interrupted(string message) => Dispatcher.UIThread.Post(() =>
            {
                if (session != current || current.IsCancellationRequested) return;
                finalStatus = message;
                current.Cancel();
            });
            void TabSelected() => Dispatcher.UIThread.Post(() =>
            {
                if (session == current && !current.IsCancellationRequested && running is null)
                    Status.Text = "Tab selected. Getting the listening link…";
            });

            if (online)
            {
                var share = await Task.Run(() => OnlineShare.StartAsync(audio, tab ? null : source, password, quality,
                    Interrupted, OpenCaptureBrowser, TabSelected, current.Token));
                running = share;
                current.Token.ThrowIfCancellationRequested();
                LinkBox.Text = share.Link.AbsoluteUri;
                CopyLinkButton.IsEnabled = true;
                Status.Text = tab ? "Sharing live. Keep the browser capture page open." : "Sharing system audio live.";
            }
            else
            {
                running = await Task.Run(() => audio.Start(source!, outputs, Interrupted), current.Token);
                current.Token.ThrowIfCancellationRequested();
                Status.Text = "Playing on selected outputs.";
            }
            ShareButton.Content = online ? "Stop sharing" : "Stop playback";
            await Task.Delay(Timeout.InfiniteTimeSpan, current.Token);
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Trace.TraceError(ex.ToString());
            finalStatus = ex is InvalidOperationException ? ex.Message : online
                ? "Couldn’t start sharing. Check your connection and try again."
                : "Couldn’t start playback. Check your audio devices and try again.";
        }
        finally
        {
            ShareButton.IsEnabled = false;
            CopyLinkButton.IsEnabled = false;
            LinkBox.Clear();
            if (running is not null)
            {
                try { await Task.Run(running.Dispose); }
                catch (Exception ex)
                {
                    Trace.TraceError(ex.ToString());
                    finalStatus = online ? "Sharing stopped. The listener may take a moment to update." : "Playback ended.";
                }
                if (online) ResetPassword();
            }
            Password.IsReadOnly = false;
            Quality.IsEnabled = Mode.IsEnabled = DeviceCard.IsEnabled = true;
            ShareButton.Content = online ? "Start sharing" : "Start playback";
            ShareButton.IsEnabled = true;
            Status.Text = finalStatus;
            session = null;
            if (closeRequested) Close();
        }
    }

    private static void OpenCaptureBrowser(Uri address)
    {
        if (!OperatingSystem.IsLinux())
        {
            TabCapture.OpenInBrowser(address);
            return;
        }

        foreach (string name in new[] { "google-chrome", "chromium", "chromium-browser", "microsoft-edge", "microsoft-edge-stable" })
        {
            string? browser = PublicTunnel.FindExecutable(name);
            if (browser is null) continue;
            var start = new ProcessStartInfo(browser) { UseShellExecute = false };
            start.ArgumentList.Add(address.AbsoluteUri);
            try
            {
                using var opened = Process.Start(start);
                return;
            }
            catch (System.ComponentModel.Win32Exception) { }
        }
        throw new InvalidOperationException("Install Chrome, Chromium, or Edge to share tab audio.");
    }

    private void ResetPassword() => Password.Text = RandomNumberGenerator.GetHexString(16);

    private async void CopyPassword(object? sender, RoutedEventArgs args) =>
        await Copy(Password.Text, "Password copied.");

    private async void CopyLink(object? sender, RoutedEventArgs args) =>
        await Copy(LinkBox.Text, "Listening link copied.");

    private async Task Copy(string? value, string message)
    {
        if (string.IsNullOrEmpty(value) || Clipboard is not { } clipboard) return;
        try
        {
            await clipboard.SetTextAsync(value);
            Status.Text = message;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning(ex.Message);
            Status.Text = "Couldn’t copy to the clipboard.";
        }
    }
}
