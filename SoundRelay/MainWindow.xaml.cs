using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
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
    private readonly DispatcherTimer refreshTimer;
    private readonly HashSet<string> selected = [];
    private AudioSnapshot? snapshot;
    private AudioDevice? pinnedSource;
    private IDisposable? session;
    private CancellationTokenSource? openingOnline;
    private bool busy, closing;
    private int generation;
    private string? detail, startupInterruption;

    private AudioDevice? CurrentSource => pinnedSource is null
        ? snapshot?.DefaultOutput
        : snapshot?.Devices.FirstOrDefault(device => device.Id == pinnedSource.Id);

    public MainWindow() : this(new WindowsAudioSystem()) { }

    internal MainWindow(IAudioSystem audio)
    {
        this.audio = audio;
        InitializeComponent();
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
                detail = "Couldn’t read your playback devices. Open Windows Sound or try Refresh.";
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
            if (session is not null && !busy &&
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

        if (snapshot is null || CurrentSource is not AudioDevice source) return;
        bool online = InternetMode.IsChecked == true;
        var outputs = online ? [] : snapshot.Devices.Where(device => selected.Contains(device.Id) && device.Id != source.Id).ToArray();
        if (!online && outputs.Length == 0) return;

        detail = null;
        startupInterruption = null;
        busy = true;
        int attempt = ++generation;
        using var opening = online ? new CancellationTokenSource() : null;
        openingOnline = opening;
        UpdateControls();
        void Interrupted(string message) => Dispatcher.BeginInvoke(() => AudioInterrupted(attempt, message));
        try
        {
            session = online
                ? await Task.Run(() => OnlineShare.StartAsync(audio, source, Interrupted, opening!.Token))
                : await Task.Run(() => audio.Start(source, outputs, Interrupted));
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
        }

        if (session is null)
        {
            FinishTransition();
            return;
        }

        string? failure = startupInterruption;
        if (CurrentSource?.Id != source.Id || outputs.Any(output => !selected.Contains(output.Id)))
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
        var onlineShare = session as OnlineShare;
        var source = CurrentSource;
        ShareModes.IsEnabled = !busy && !sharing;
        InternetPanel.Visibility = onlineMode ? Visibility.Visible : Visibility.Collapsed;
        LocalOutputsPanel.Visibility = onlineMode ? Visibility.Collapsed : Visibility.Visible;
        SourcePicker.IsEnabled = !busy && !sharing && snapshot?.Devices.Count > 0;
        OutputList.IsEnabled = !busy && !sharing;
        RefreshButton.IsEnabled = !busy;
        ShareButton.IsEnabled = openingOnline is { IsCancellationRequested: false } ||
            (!busy && (sharing || (source is not null && (onlineMode || selected.Count > 0))));
        ShareButton.Content = openingOnline is not null ? "_Cancel" : sharing ? "_Stop sharing"
            : onlineMode ? "_Start online sharing" : "_Start sharing";
        SourceHint.Text = source is null
            ? pinnedSource is null ? "Connect a playback device or choose a source." : "Reconnect this device or choose another source."
            : source.Id != snapshot?.DefaultOutput?.Id
                ? "Send your browser or player to this device in Windows Sound → Volume mixer."
                : "Sound Relay copies the audio playing on this device.";
        OutputHint.Text = sharing
            ? "Stop sharing to change the source or outputs."
            : "Select the devices you want to listen on.";
        InternetHint.Text = onlineShare is null
            ? "Start sharing to create a link someone can open in their browser."
            : "Send this link only to people you want to listen. It expires when you stop sharing.";
        ListeningLinkPanel.Visibility = onlineShare is not null && !busy ? Visibility.Visible : Visibility.Collapsed;
        string link = onlineShare?.Link.AbsoluteUri ?? "";
        if (ListeningLink.Text != link)
        {
            ListeningLink.Text = link;
            CopyListeningLink.Content = "Copy link";
        }
        StateDot.Fill = detail is not null ? ErrorBrush
            : sharing || (source is not null && (onlineMode || selected.Count > 0)) ? ReadyBrush : IdleBrush;
        int listeners = onlineShare?.ListenerCount ?? 0;
        string state = busy ? (sharing ? "Stopping…" : onlineMode ? "Creating the link…" : "Starting…")
            : detail is not null ? onlineMode ? "Check online sharing" : "Check audio devices"
            : onlineShare is not null ? listeners == 0 ? "Waiting for a listener" : $"{listeners} {(listeners == 1 ? "listener" : "listeners")} connected"
            : sharing ? $"Sharing to {selected.Count + 1} devices"
            : source is null ? pinnedSource is null ? "Waiting for Windows audio" : "Source disconnected"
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
