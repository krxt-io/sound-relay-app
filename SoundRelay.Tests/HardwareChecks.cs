using System.Runtime.InteropServices;
using System.Windows.Controls;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using SoundRelay;
using static Program;

internal static class HardwareChecks
{
    internal static async Task Run()
    {
        var audio = new WindowsAudioSystem();
        var snapshot = audio.Discover();
        var source = snapshot.DefaultOutput ?? throw new InvalidOperationException("Hardware test requires a Windows default output.");
        var outputs = snapshot.Devices.Where(device => device.Id != source.Id).ToArray();
        Check(outputs.Length > 0, "Hardware test requires at least two active Windows playback devices.");

        using var enumerator = new MMDeviceEnumerator();
        using var primary = enumerator.GetDevice(source.Id);
        using var sourceProbe = new Probe(primary);
        using var destinations = new Probes(enumerator, outputs);
        using var tone = StartTone(primary);
        await WaitUntil(() => sourceProbe.Hits >= 3, $"No test signal at the primary endpoint: {source.Name}.", 7000);
        Check(destinations.Items.All(output => output.Probe.Hits == 0), "The test signal leaked to an additional output before sharing.");

        var unavailable = new AudioDevice("{0.0.0.00000000}.{00000000-0000-0000-0000-000000000000}", "Unavailable test output");
        try
        {
            using var unexpected = audio.Start(source, [outputs[0], unavailable], _ => { });
            throw new Exception("An unavailable Windows endpoint should fail startup.");
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains(unavailable.Name, StringComparison.Ordinal))
        {
            Pass("An unavailable Windows output rolls back a partially opened route");
        }

        var window = new MainWindow();
        window.Show();
        try
        {
            var share = WindowChecks.Find<Button>(window, "ShareButton");
            var state = WindowChecks.Find<TextBlock>(window, "StateLabel");
            var detail = WindowChecks.Find<TextBlock>(window, "StatusDetail");
            Check(WindowChecks.Find<ComboBox>(window, "SourcePicker").Text == $"Windows default · {source.Name}",
                "UI should show the real default output.");
            foreach (var group in outputs.GroupBy(output => output.Name))
                for (int i = 0; i < group.Count(); i++)
                    WindowChecks.Toggle(window, group.Key, i);

            WindowChecks.Invoke(share);
            await WaitUntil(() => state.Text.StartsWith("Sharing to", StringComparison.Ordinal) || detail.Text.Length > 0,
                "Sound Relay did not start the real route.", 10000);
            Check(detail.Text.Length == 0, $"Real route failed to start. {detail.Text}");
            foreach (var item in destinations.Items)
            {
                await WaitUntil(() => item.Probe.Hits >= 4, $"No stereo test signal reached {item.Name}. {detail.Text}", 9000);
                Pass($"Windows audio signal reached {item.Name} from {source.Name} through the app");
            }

            WindowChecks.Invoke(share);
            await WaitUntil(() => share.IsEnabled && !state.Text.StartsWith("Sharing to", StringComparison.Ordinal),
                "The real audio session failed to stop.");
            await Task.Delay(850);
            int[] stopped = destinations.Items.Select(output => output.Probe.Hits).ToArray();
            int primaryBefore = sourceProbe.Hits;
            await Task.Delay(600);
            Check(sourceProbe.Hits > primaryBefore && destinations.Items.Select(output => output.Probe.Hits).SequenceEqual(stopped),
                "Stopping should silence destinations while leaving the primary playing.");
            Pass("Stopping the real route clears every destination while the original audio continues");
        }
        finally
        {
            window.Close();
        }

        tone.Stop();
        await Task.Delay(850);
        foreach (var output in outputs)
        {
            using var other = enumerator.GetDevice(output.Id);
            using var reverseTone = StartTone(other);
            var pinned = new MainWindow();
            pinned.Show();
            try
            {
                int sourceIndex = 1 + snapshot.Devices.ToList().IndexOf(output);
                WindowChecks.SelectSource(pinned, sourceIndex);
                Check(WindowChecks.Find<ComboBox>(pinned, "SourcePicker").Text == output.Name,
                    "The selected non-default output should become the audio source.");
                int occurrence = snapshot.Devices.TakeWhile(device => device.Id != source.Id)
                    .Count(device => device.Id != output.Id && device.Name == source.Name);
                WindowChecks.Toggle(pinned, source.Name, occurrence);
                var share = WindowChecks.Find<Button>(pinned, "ShareButton");
                var detail = WindowChecks.Find<TextBlock>(pinned, "StatusDetail");
                int previous = sourceProbe.Hits;
                WindowChecks.Invoke(share);
                await WaitUntil(() => sourceProbe.Hits >= previous + 4 || detail.Text.Length > 0,
                    $"No test signal reached {source.Name} from {output.Name}.", 9000);
                Check(detail.Text.Length == 0, $"The manual source route failed. {detail.Text}");
                Check(audio.Discover().DefaultOutput?.Id == source.Id, "Choosing an explicit source must keep the Windows default.");
                Pass($"The source picker routed audio from {output.Name} to {source.Name} while the Windows default stayed the same");
                WindowChecks.Invoke(share);
                await WaitUntil(() => share.IsEnabled && (string)share.Content == "_Start sharing", "The manual source route failed to stop.");
            }
            finally
            {
                pinned.Close();
            }
        }
    }

    internal static WasapiPlayer StartTone(MMDevice device)
    {
        var tone = new WasapiPlayerBuilder().WithDevice(device).WithLatency(35).Build();
        try
        {
            tone.Init(new StereoTone());
            tone.Play();
            return tone;
        }
        catch
        {
            tone.Dispose();
            throw;
        }
    }

    private sealed class Probes : IDisposable
    {
        internal List<(string Name, MMDevice Device, Probe Probe)> Items { get; } = [];
        internal Probes(MMDeviceEnumerator enumerator, AudioDevice[] devices)
        {
            try
            {
                foreach (var output in devices)
                {
                    var device = enumerator.GetDevice(output.Id);
                    try { Items.Add((output.Name, device, new Probe(device))); }
                    catch { device.Dispose(); throw; }
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }
        public void Dispose()
        {
            foreach (var item in Items)
            {
                item.Probe.Dispose();
                item.Device.Dispose();
            }
        }
    }

    private const double Left = 1301;
    private const double Right = 1979;
    private static readonly WaveFormat TestFormat = WaveFormat.CreateIeeeFloatWaveFormat(RelayBuffer.SampleRate, 2);

    internal sealed class StereoTone : IWaveProvider
    {
        private int position;
        public WaveFormat WaveFormat => TestFormat;
        public int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public int Read(Span<byte> buffer)
        {
            var samples = MemoryMarshal.Cast<byte, float>(buffer);
            for (int i = 0; i < samples.Length; i += 2)
            {
                samples[i] = (float)(0.008 * Math.Sin(2 * Math.PI * Left * position / TestFormat.SampleRate));
                samples[i + 1] = (float)(0.008 * Math.Sin(2 * Math.PI * Right * position / TestFormat.SampleRate));
                if (++position == TestFormat.SampleRate) position = 0;
            }
            return buffer.Length;
        }
    }

    private sealed class Probe : IDisposable
    {
        private const int Window = 1024;
        private readonly WasapiRecorder recorder;
        private double l1, l2, r1, r2;
        private int frames, hits;
        private static readonly double LeftCoefficient = 2 * Math.Cos(2 * Math.PI * Left / TestFormat.SampleRate);
        private static readonly double RightCoefficient = 2 * Math.Cos(2 * Math.PI * Right / TestFormat.SampleRate);
        internal int Hits => Volatile.Read(ref hits);

        internal Probe(MMDevice device)
        {
            recorder = new WasapiRecorderBuilder().WithDevice(device).WithLoopbackCapture().WithFormat(TestFormat)
                .WithBufferLength(30).Build();
            recorder.DataAvailable += Detect;
            try { recorder.StartRecording(); }
            catch { recorder.Dispose(); throw; }
        }

        private void Detect(ReadOnlySpan<byte> bytes, AudioClientBufferFlags flags, long devicePosition, long clock)
        {
            var samples = MemoryMarshal.Cast<byte, float>(bytes);
            for (int i = 0; i < samples.Length; i += 2)
            {
                (l1, l2) = (samples[i] + LeftCoefficient * l1 - l2, l1);
                (r1, r2) = (samples[i + 1] + RightCoefficient * r1 - r2, r1);
                if (++frames != Window) continue;

                double lPower = l1 * l1 + l2 * l2 - LeftCoefficient * l1 * l2;
                double rPower = r1 * r1 + r2 * r2 - RightCoefficient * r1 * r2;
                const double MinAmplitude = 0.0016;
                // A matching tone must be present in both channels.
                const double MinPower = Window * MinAmplitude / 2 * (Window * MinAmplitude / 2);
                if (lPower > MinPower && rPower > MinPower) Interlocked.Increment(ref hits);
                l1 = l2 = r1 = r2 = 0;
                frames = 0;
            }
        }

        public void Dispose() => recorder.Dispose();
    }
}
