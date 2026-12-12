using System.ComponentModel;
using System.Diagnostics;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace SoundRelay;

public partial class MainWindow : Window
{
    private static readonly Brush ReadyBrush = MakeBrush(41, 116, 80);
    private static readonly Brush ErrorBrush = MakeBrush(171, 76, 41);
    private static readonly Brush IdleBrush = MakeBrush(135, 151, 142);
    private readonly IAudioSystem audio;
    private readonly Action<Uri> openTab;
    private readonly RemoteCertificateValidationCallback? relayCertificateValidation;
    private readonly DispatcherTimer refreshTimer;
    private readonly HashSet<string> selected = [];
    private AudioSnapshot? snapshot;
    private AudioDevice? pinnedSource;
    private IDisposable? session;
    private CancellationTokenSource? openingOnline;
    private bool busy, closing, waitingForTab;
    private int generation;
    private string? detail, startupInterruption;

    private AudioDevice? CurrentSource => pinnedSource is null
        ? snapshot?.DefaultOutput
        : snapshot?.Devices.FirstOrDefault(device => device.Id == pinnedSource.Id);
    private bool UsesBrowserTab => InternetMode.IsChecked == true && BrowserMode.IsChecked == true;

    public MainWindow() : this(new WindowsAudioSystem()) { }

    internal MainWindow(IAudioSystem audio, Action<Uri>? openTab = null,
        RemoteCertificateValidationCallback? relayCertificateValidation = null)
    {
        this.audio = audio;
        this.openTab = openTab ?? TabCapture.OpenInBrowser;
        this.relayCertificateValidation = relayCertificateValidation;
        InitializeComponent();
        ListeningPassword.Password = RandomNumberGenerator.GetHexString(16);
        refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        refreshTimer.Tick += (_, _) => RefreshDevices();
        Loaded += (_, _) =>
        {
            RefreshDevices();
            refreshTimer.Start();
        };
    }

    private void RefreshClicked(object sender, RoutedEventArgs e)
    {
        if (session is null && !busy) detail = null;
        RefreshDevices();
    }

    private async void RefreshDevices()
    {
        AudioSnapshot current;
        try
        {
            current = audio.Discover();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning(ex.ToString());
            if (session is null && !busy)
            {
                snapshot = null;
                RefreshSourceChoices();
                OutputList.ItemsSource = null;
                EmptyCard.Visibility = Visibility.Collapsed;
                if (!UsesBrowserTab) detail = "Couldn’t read your playback devices. Open Windows Sound or try Refresh.";
                UpdateControls();
            }
            return;
        }

        var previous = snapshot;
        var previousSource = CurrentSource;
        snapshot = current;
        bool changed = previous?.DefaultOutput != current.DefaultOutput ||
            previous is null || !previous.Devices.SequenceEqual(current.Devices);
        if (changed)
        {
            RefreshSourceChoices();
            bool lostOutput = RefreshOutputChoices();
            if (session is not null and not OnlineShare { UsesBrowserTab: true } && !busy &&
                (previousSource?.Id != CurrentSource?.Id || (session is not OnlineShare && lostOutput)))
            {
                await StopSharing("A playback device changed. Check your selections and start again.");
                return;
            }

            if (session is null && !busy && previous is null) detail = null;
        }
        UpdateControls();
    }

    private void RefreshSourceChoices()
    {
        var defaultOutput = snapshot?.DefaultOutput;
        var choices = new List<SourceChoice>
        {
            new(null, defaultOutput is null ? "Windows default" : $"Windows default · {defaultOutput.Name}")
        };
        if (snapshot is not null)
            choices.AddRange(snapshot.Devices.Select(device => new SourceChoice(device, device.Name)));
        if (pinnedSource is not null && CurrentSource is null)
            choices.Add(new SourceChoice(pinnedSource, $"{pinnedSource.Name} (disconnected)"));

        SourcePicker.ItemsSource = choices;
        SourcePicker.SelectedItem = choices.First(choice => choice.Device?.Id == pinnedSource?.Id);
    }

    private bool RefreshOutputChoices()
    {
        string? sourceId = CurrentSource?.Id;
        var additional = snapshot?.Devices.Where(device => device.Id != sourceId).ToArray() ?? [];
        int beforeCount = selected.Count;
        selected.IntersectWith(additional.Select(device => device.Id));
        OutputList.ItemsSource = additional.Select(device => new Choice(device.Id, device.Name, selected.Contains(device.Id))).ToArray();
        EmptyCard.Visibility = additional.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        return selected.Count < beforeCount;
    }

    private void SelectSource(object sender, SelectionChangedEventArgs e)
    {
        if (SourcePicker.SelectedItem is not SourceChoice choice || choice.Device?.Id == pinnedSource?.Id) return;
        pinnedSource = choice.Device;
        detail = null;
        RefreshOutputChoices();
        UpdateControls();
    }

    private void SelectionChanged(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: Choice choice } checkBox)
        {
            if (checkBox.IsChecked == true)
                selected.Add(choice.Id);
            else
                selected.Remove(choice.Id);

            if (session is null && !busy) detail = null;
            UpdateControls();
        }
    }

    private void ChangeShareMode(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        detail = null;
        UpdateControls();
    }

    private async void ToggleSharing(object sender, RoutedEventArgs e)
    {
        if (openingOnline is not null)
        {
            openingOnline.Cancel();
            UpdateControls();
            return;
        }
        if (busy) return;
        if (session is not null)
        {
            await StopSharing();
            return;
        }

        bool online = InternetMode.IsChecked == true;
        bool tab = UsesBrowserTab;
        var source = CurrentSource;
        if (!tab && source is null) return;
        string password = online ? ListeningPassword.Password : "";
        var quality = (AudioQuality)Math.Max(0, AudioQualityPicker.SelectedIndex);
        if (online && !InternetStream.IsValidPassword(password)) return;
        var outputs = online ? [] : snapshot!.Devices.Where(device => selected.Contains(device.Id) && device.Id != source!.Id).ToArray();
        if (!online && outputs.Length == 0) return;

        detail = null;
        startupInterruption = null;
        busy = true;
        waitingForTab = tab;
        int attempt = ++generation;
        using var opening = online ? new CancellationTokenSource() : null;
        openingOnline = opening;
        UpdateControls();
        void Interrupted(string message) => Dispatcher.BeginInvoke(() => AudioInterrupted(attempt, message));
        void TabSelected() => Dispatcher.BeginInvoke(() =>
        {
            if (attempt != generation) return;
            waitingForTab = false;
            UpdateControls();
        });
        try
        {
            session = online
                ? await Task.Run(() => OnlineShare.StartAsync(audio, tab ? null : source, password, quality, Interrupted,
                    openTab, TabSelected, opening!.Token, relayCertificateValidation))
                : await Task.Run(() => audio.Start(source!, outputs, Interrupted));
        }
        catch (OperationCanceledException) when (opening?.IsCancellationRequested == true) { }
        catch (Exception ex)
        {
            Trace.TraceWarning(ex.ToString());
            detail = ex.Message;
        }
        finally
        {
            openingOnline = null;
            waitingForTab = false;
        }

        if (session is null)
        {
            detail ??= startupInterruption;
            FinishTransition();
            return;
        }

        string? failure = startupInterruption;
        if (!tab && (CurrentSource?.Id != source!.Id || outputs.Any(output => !selected.Contains(output.Id))))
            failure ??= "A playback device changed. Check your selections and start again.";
        if (failure is not null || opening?.IsCancellationRequested == true)
            await StopSharing(failure);
        else
            FinishTransition();
    }

    private async void AudioInterrupted(int attempt, string message)
    {
        if (attempt != generation) return;
        if (busy)
        {
            startupInterruption = message;
            openingOnline?.Cancel();
            return;
        }
        if (session is not null) await StopSharing(message);
    }

    private async Task StopSharing(string? message = null)
    {
        var running = session;
        if (running is null) return;
        generation++;
        busy = true;
        UpdateControls();
        try
        {
            await Task.Run(running.Dispose);
            detail = message;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning(ex.ToString());
            detail = "Windows interrupted playback while stopping the share.";
        }
        finally
        {
            session = null;
            if (running is OnlineShare) ListeningPassword.Password = RandomNumberGenerator.GetHexString(16);
            FinishTransition();
        }
    }

    private void FinishTransition()
    {
        busy = false;
        UpdateControls();
        if (closing)
        {
            closing = false;
            Close();
        }
    }

    private void UpdateControls()
    {
        bool sharing = session is not null;
        bool onlineMode = InternetMode.IsChecked == true;
        bool tab = UsesBrowserTab;
        bool validPassword = InternetStream.IsValidPassword(ListeningPassword.Password);
        bool canStart = (tab || CurrentSource is not null) && (onlineMode ? validPassword : selected.Count > 0);
        var onlineShare = session as OnlineShare;
        var source = CurrentSource;
        ShareModes.IsEnabled = !busy && !sharing;
        OnlineSources.Visibility = onlineMode ? Visibility.Visible : Visibility.Collapsed;
        OnlineSources.IsEnabled = !busy && !sharing;
        PlaybackSourceCard.Visibility = tab ? Visibility.Collapsed : Visibility.Visible;
        InternetPanel.Visibility = onlineMode ? Visibility.Visible : Visibility.Collapsed;
        LocalOutputsPanel.Visibility = onlineMode ? Visibility.Collapsed : Visibility.Visible;
        SourcePicker.IsEnabled = !busy && !sharing && snapshot?.Devices.Count > 0;
        OutputList.IsEnabled = !busy && !sharing;
        RefreshButton.IsEnabled = !busy;
        ListeningPassword.IsEnabled = !busy && !sharing;
        AudioQualityPicker.IsEnabled = !busy && !sharing;
        CopyListeningPassword.IsEnabled = validPassword && !busy;
        PasswordHint.Text = validPassword ? "Send the password separately from the link." : "Use 12 to 128 characters.";
        ShareButton.IsEnabled = openingOnline is { IsCancellationRequested: false } ||
            (!busy && (sharing || canStart));
        ShareButton.Content = openingOnline is not null ? "_Cancel" : sharing ? "_Stop sharing"
            : onlineMode ? "_Start online sharing" : "_Start sharing";
        SourceHint.Text = tab ? "Choose a tab in Chrome or Edge. Leave the host controls open and copy the link here." : source is null
            ? pinnedSource is null ? "Connect a playback device or choose a source." : "Reconnect this device or choose another source."
            : source.Id != snapshot?.DefaultOutput?.Id
                ? "Send your browser or player to this device in Windows Sound → Volume mixer."
                : "Sound Relay copies the audio playing on this device.";
        OutputHint.Text = sharing
            ? "Stop sharing to change the source or outputs."
            : "Select the devices you want to listen on.";
        InternetHint.Text = onlineShare is null
            ? "Start sharing to generate your link."
            : onlineShare.UsesBackup ? "Backup link via localhost.run. It expires when you stop sharing."
            : "The link expires when you stop sharing.";
        ListeningLinkPanel.Visibility = onlineShare is not null && !busy ? Visibility.Visible : Visibility.Collapsed;
        string link = onlineShare?.Link.AbsoluteUri ?? "";
        if (ListeningLink.Text != link)
        {
            ListeningLink.Text = link;
            CopyListeningLink.Content = "Copy link";
        }
        StateDot.Fill = detail is not null ? ErrorBrush
            : sharing || canStart ? ReadyBrush : IdleBrush;
        int listeners = onlineShare?.ListenerCount ?? 0;
        string state = busy ? (sharing ? "Stopping…" : waitingForTab ? "Choose a tab in your browser" : onlineMode ? "Creating the link…" : "Starting…")
            : detail is not null ? onlineMode ? "Check online sharing" : "Check audio devices"
            : onlineShare is not null ? listeners == 0 ? "Waiting for a listener" : $"{listeners} {(listeners == 1 ? "listener" : "listeners")} connected"
            : sharing ? $"Sharing to {selected.Count + 1} devices"
            : source is null && !tab ? pinnedSource is null ? "Waiting for Windows audio" : "Source disconnected"
            : onlineMode && !validPassword ? "Set a listening password"
            : onlineMode ? "Ready to share online"
            : selected.Count == 0 ? "Choose an output"
            : selected.Count == 1 ? "1 additional output selected"
            : $"{selected.Count} additional outputs selected";
        Announce(StateLabel, state);
        StatusDetail.Visibility = detail is null ? Visibility.Collapsed : Visibility.Visible;
        Announce(StatusDetail, detail ?? "");
    }

    private void CopyLink(object sender, RoutedEventArgs e)
    {
        if (session is not OnlineShare online || busy) return;
        try
        {
            Clipboard.SetText(online.Link.AbsoluteUri);
            CopyListeningLink.Content = "Copied";
        }
        catch (ExternalException)
        {
            ListeningLink.Focus();
            ListeningLink.SelectAll();
        }
    }

    private void ChangePassword(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        CopyListeningPassword.Content = "Copy password";
        UpdateControls();
    }

    private void CopyPassword(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(ListeningPassword.Password);
            CopyListeningPassword.Content = "Copied";
        }
        catch (ExternalException)
        {
            detail = "Couldn’t copy the password. Try Copy password again.";
            UpdateControls();
        }
    }

    private void OpenSettings(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string page }) return;
        try
        {
            Process.Start(new ProcessStartInfo(page) { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
            detail = page.EndsWith("bluetooth", StringComparison.Ordinal)
                ? "Open Windows Settings and choose Bluetooth & devices."
                : "Open Windows Settings and choose System → Sound.";
            UpdateControls();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;
        if (busy || session is not null)
        {
            e.Cancel = true;
            closing = true;
            refreshTimer.Stop();
            openingOnline?.Cancel();
            if (!busy) _ = StopSharing();
            return;
        }
        refreshTimer.Stop();
    }

    private static void Announce(TextBlock label, string value)
    {
        if (label.Text == value) return;
        label.Text = value;
        UIElementAutomationPeer.FromElement(label)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private static Brush MakeBrush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }

    private sealed record Choice(string Id, string Name, bool Selected);
    private sealed record SourceChoice(AudioDevice? Device, string Label)
    {
        public override string ToString() => Label;
    }
}
