using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SoundRelay;
using static Program;

internal static class WindowChecks
{
    private static readonly AudioDevice Speakers = new("speakers", "Speakers (Realtek Audio)");
    private static readonly AudioDevice Buds = new("buds", "Studio Buds");
    private static readonly AudioDevice Wired = new("wired", "Wired headphones");
    private static readonly AudioDevice OtherBuds = new("other-buds", "Pocket Earbuds");

    internal static async Task Run(string? preview)
    {
        var audio = new FakeAudio { Devices = [Speakers, OtherBuds, Buds, Wired] };
        var window = new MainWindow(audio);
        window.Show();
        try
        {
            var button = Find<Button>(window, "ShareButton");
            Check(Find<Image>(window, "BrandIcon").Source is BitmapSource { PixelWidth: 256 } &&
                window.Icon is not null, "The branded desktop image and window icon should load.");
            var source = Find<ComboBox>(window, "SourcePicker");
            var state = Find<TextBlock>(window, "StateLabel");
            var detail = Find<TextBlock>(window, "StatusDetail");
            var list = Find<ItemsControl>(window, "OutputList");
            Check(source.Text == $"Windows default · {Speakers.Name}" && list.Items.Count == 3 && !button.IsEnabled,
                "Initial device list or start state.");
            Check(!Descendants<CheckBox>(window).Any(box => AutomationProperties.GetName(box) == Speakers.Name),
                "The primary device must not be a destination.");
            Pass("Window opens with the Windows default and a disabled Share button");

            Toggle(window, Buds.Name);
            Toggle(window, Wired.Name);
            Check(button.IsEnabled && state.Text.StartsWith("2 additional"), "Selecting two outputs should enable Start.");
            Invoke(button);
            await WaitUntil(() => state.Text == "Sharing to 3 devices", "The window did not enter the sharing state.");
            Check(audio.LastSource == Speakers && audio.LastOutputs.SequenceEqual(new[] { Buds, Wired }),
                "Exactly the selected outputs should reach the routing engine.");
            Check(!list.IsEnabled && button.IsEnabled, "The choices should lock while sharing.");
            Pass("UI Automation selects two devices and starts one-to-many routing");

            Invoke(button);
            await WaitUntil(() => audio.Disposals == 1 && list.IsEnabled, "Stop did not release the route.");
            Check(button.IsEnabled && state.Text.StartsWith("2 additional"), "Manual Stop should keep prior selections.");
            Pass("Stop releases the session and keeps selections");

            audio.StartFailure = "Couldn’t open Studio Buds.";
            Invoke(button);
            await WaitUntil(() => detail.Text == audio.StartFailure && button.IsEnabled, "Missing startup failure recovery.");
            audio.StartFailure = null;
            Invoke(button);
            await WaitUntil(() => !list.IsEnabled && state.Text == "Sharing to 3 devices", "Retry did not resume playback.");
            Pass("An output-open error is visible and the route can be retried");

            // Exercise the automatic refresh, with no click on Refresh.
            audio.Devices = [Speakers, Buds, OtherBuds];
            await WaitUntil(() => audio.Disposals == 2 && list.IsEnabled && detail.Text.Contains("changed"),
                "Disconnect did not stop sharing.", 5500);
            Check(list.Items.Count == 2 && button.IsEnabled, "Disconnect should remove only the missing selection.");
            Pass("Automatic refresh handles an unplugged output while sharing");

            Invoke(button);
            await WaitUntil(() => state.Text == "Sharing to 2 devices", "Could not start with remaining device.");
            audio.Primary = OtherBuds;
            Invoke(Find<Button>(window, "RefreshButton"));
            await WaitUntil(() => audio.Disposals == 3 && list.IsEnabled, "A new Windows default must invalidate the route.");
            Check(source.Text == $"Windows default · {OtherBuds.Name}", "The new default should be displayed.");
            Pass("Changing the Windows default stops the previous route");

            Invoke(button);
            await WaitUntil(() => state.Text == "Sharing to 2 devices", "Sharing with the new default failed.");
            audio.Interrupt?.Invoke("Lost audio on Studio Buds.");
            await WaitUntil(() => audio.Disposals == 4 && list.IsEnabled && detail.Text.Contains("Lost audio"),
                "The window did not recover from a playback callback.");
            Pass("Playback interruption stops playback and reports the device");

            audio.Devices = [];
            audio.Primary = null;
            Invoke(Find<Button>(window, "RefreshButton"));
            await WaitUntil(() => state.Text == "Waiting for Windows audio", "No-audio state did not appear.");
            Check(!button.IsEnabled && list.Items.Count == 0 && Find<Border>(window, "EmptyCard").IsVisible,
                "The empty state should be actionable only when devices are attached.");
            Pass("No devices and no Windows default show a usable empty state");

            audio.Devices = [Speakers, Wired];
            audio.Primary = Speakers;
            Invoke(Find<Button>(window, "RefreshButton"));
            await WaitUntil(() => list.Items.Count == 1, "Refresh did not restore the new devices.");
            Toggle(window, Wired.Name);
            audio.StartGate = new ManualResetEventSlim();
            Invoke(button);
            await WaitUntil(() => state.Text == "Starting…", "The delayed startup did not enter its busy state.");
            window.Close();
            Check(window.IsVisible, "Closing should wait for an in-flight startup to release Windows audio.");
            audio.StartGate.Set();
            await WaitUntil(() => !window.IsVisible && audio.Disposals == 5, "Close leaked an in-flight route.");
            Pass("Closing during startup releases the resulting audio session");
        }
        finally
        {
            audio.StartGate?.Set();
            if (window.IsVisible) window.Close();
        }

        await RunPinnedSource(preview);
    }

    private static async Task RunPinnedSource(string? preview)
    {
        var audio = new FakeAudio { Devices = [Speakers, OtherBuds, Buds, Wired] };
        var window = new MainWindow(audio);
        window.Show();
        try
        {
            var source = Find<ComboBox>(window, "SourcePicker");
            var button = Find<Button>(window, "ShareButton");
            var state = Find<TextBlock>(window, "StateLabel");
            var refresh = Find<Button>(window, "RefreshButton");
            Toggle(window, Buds.Name);
            Toggle(window, Wired.Name);

            SelectSource(window, 3);
            Check(source.Text == Buds.Name && state.Text == "1 additional output selected",
                "The chosen source should replace its own destination selection and retain other choices.");
            Check(!Descendants<CheckBox>(window).Any(box => AutomationProperties.GetName(box) == Buds.Name),
                "The source should never also be displayed as a destination.");
            Toggle(window, OtherBuds.Name);
            Invoke(button);
            await WaitUntil(() => state.Text == "Sharing to 3 devices", "The selected non-default source did not start.");
            Check(audio.LastSource == Buds && audio.LastOutputs.SequenceEqual(new[] { OtherBuds, Wired }) && !source.IsEnabled,
                "The route should use the pinned source and both selected destinations.");
            Pass("A chosen non-default source shares to two destinations and excludes itself");

            if (preview is not null) SavePreview(window, preview);
            audio.Primary = Wired;
            Invoke(refresh);
            await WaitUntil(() => source.Items.Count > 0 && source.Items[0].ToString()!.Contains(Wired.Name),
                "The changed Windows default was not discovered.");
            Check(audio.Disposals == 0 && state.Text == "Sharing to 3 devices" && source.Text == Buds.Name,
                "A Windows default change should not stop a pinned source.");
            Pass("Changing the Windows default leaves the explicitly selected source running");

            audio.Devices = [Speakers, OtherBuds, Wired];
            Invoke(refresh);
            await WaitUntil(() => audio.Disposals == 1 && source.IsEnabled, "Disconnecting the chosen source did not stop the route.");
            Check(source.Text == $"{Buds.Name} (disconnected)" && !button.IsEnabled,
                "A disconnected source should stay selected and block Start.");
            audio.Devices = [Speakers, OtherBuds, Buds, Wired];
            Invoke(refresh);
            await WaitUntil(() => source.Text == Buds.Name && button.IsEnabled,
                "Reconnecting the chosen source did not restore its selection.");
            Check(audio.Disposals == 1 && (string)button.Content == "_Start sharing", "Reconnect should wait for an explicit restart.");
            Pass("A disconnected source stops sharing and can be restarted after reconnecting");

            SelectSource(window, 0);
            Check(source.Text == $"Windows default · {Wired.Name}" && state.Text == "1 additional output selected",
                "Returning to Windows default must exclude it from the destinations.");
            Pass("The picker can return to following the Windows default");
        }
        finally
        {
            if (window.IsVisible) window.Close();
        }
    }

    internal static T Find<T>(MainWindow window, string name) where T : FrameworkElement =>
        (T)window.FindName(name);

    internal static void SelectSource(MainWindow window, int index)
    {
        var picker = Find<ComboBox>(window, "SourcePicker");
        var peer = new ComboBoxAutomationPeer(picker);
        var dropdown = (IExpandCollapseProvider)peer.GetPattern(PatternInterface.ExpandCollapse)!;
        dropdown.Expand();
        picker.UpdateLayout();
        var options = peer.GetChildren().Where(item => item.GetPattern(PatternInterface.SelectionItem) is ISelectionItemProvider).ToArray();
        ((ISelectionItemProvider)options[index].GetPattern(PatternInterface.SelectionItem)!).Select();
        dropdown.Collapse();
    }

    internal static void Toggle(MainWindow window, string name, int occurrence = 0)
    {
        window.UpdateLayout();
        var box = Descendants<CheckBox>(window).Where(control => AutomationProperties.GetName(control) == name)
            .ElementAt(occurrence);
        ((IToggleProvider)new CheckBoxAutomationPeer(box).GetPattern(PatternInterface.Toggle)!).Toggle();
    }

    internal static void Invoke(Button button) =>
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    internal static void SavePreview(MainWindow window, string path)
    {
        var content = (FrameworkElement)window.Content;
        window.UpdateLayout();
        var target = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth),
            (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        target.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(target));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private sealed class FakeAudio : IAudioSystem
    {
        private int disposals;
        internal int Disposals => Volatile.Read(ref disposals);
        internal AudioDevice? Primary { get; set; } = Speakers;
        internal AudioDevice[] Devices { get; set; } = [];
        internal AudioDevice? LastSource { get; private set; }
        internal AudioDevice[] LastOutputs { get; private set; } = [];
        internal Action<string>? Interrupt { get; private set; }
        internal string? StartFailure { get; set; }
        internal ManualResetEventSlim? StartGate { get; set; }
        public AudioSnapshot Discover() => new(Primary, Devices);
        public IDisposable Capture(AudioDevice source, AudioSamples samples, Action<string> interrupted) =>
            throw new NotSupportedException("The local window test only uses device routing.");
        public IDisposable Start(AudioDevice source, AudioDevice[] outputs, Action<string> interrupted)
        {
            StartGate?.Wait(TimeSpan.FromSeconds(5));
            if (StartFailure is { } failure) throw new InvalidOperationException(failure);
            LastSource = source;
            LastOutputs = outputs;
            Interrupt = interrupted;
            return new Release(() => Interlocked.Increment(ref disposals));
        }

        private sealed class Release(Action release) : IDisposable
        {
            private int disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0) release();
            }
        }
    }
}
