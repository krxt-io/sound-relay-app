using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace SoundRelay.Desktop;

internal sealed class LinuxAudioSystem : IAudioSystem
{
    private const int FrameBytes = StreamFormat.SampleRate / 50 * StreamFormat.Channels * sizeof(float);
    private const string SinkPrefix = "soundrelay_capture_";

    public AudioSnapshot Discover()
    {
        using var sinks = PulseList("sinks");
        string primary = Pactl("get-default-sink").Trim();
        var devices = sinks.RootElement.EnumerateArray()
            .Select(sink => new AudioDevice(sink.GetProperty("name").GetString()!, sink.GetProperty("description").GetString()!))
            .Where(sink => !sink.Id.StartsWith(SinkPrefix, StringComparison.Ordinal))
            .OrderBy(sink => sink.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        return new(devices.FirstOrDefault(sink => sink.Id == primary), devices);
    }

    public IDisposable Capture(AudioDevice source, AudioSamples samples, Action<string> interrupted)
    {
        using var start = new Session([source], interrupted);
        string sink = SinkPrefix + start.Tag;
        start.Load("module-null-sink", "sink_name=" + sink, "rate=48000", "channels=2");
        start.Route(source, sink);
        start.Capture(sink, samples);
        return start.Commit();
    }

    public IDisposable Start(AudioDevice source, AudioDevice[] outputs, Action<string> interrupted)
    {
        if (outputs.Length == 0 || outputs.Any(output => output.Id == source.Id) ||
            outputs.Select(output => output.Id).Distinct().Count() != outputs.Length)
            throw new ArgumentException("Choose one or more distinct additional outputs.", nameof(outputs));
        using var start = new Session([source, ..outputs], interrupted);
        foreach (AudioDevice output in outputs) start.Route(source, output.Id);
        return start.Commit();
    }

    private static JsonDocument PulseList(string kind) => JsonDocument.Parse(Pactl("-f", "json", "list", kind));

    private static string Pactl(params string[] args)
    {
        var info = Command("pactl", args);
        info.RedirectStandardOutput = true;
        using var process = Process.Start(info) ?? throw AudioUnavailable();
        process.BeginErrorReadLine();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            string output = process.StandardOutput.ReadToEndAsync(limit.Token).GetAwaiter().GetResult();
            process.WaitForExitAsync(limit.Token).GetAwaiter().GetResult();
            return process.ExitCode == 0 ? output : throw AudioUnavailable();
        }
        catch (OperationCanceledException)
        {
            Stop(process);
            throw AudioUnavailable();
        }
    }

    private static ProcessStartInfo Command(string name, IEnumerable<string> args)
    {
        string path = PublicTunnel.FindExecutable(name) ??
            throw new InvalidOperationException($"Install the PulseAudio client tools to use Linux system audio ({name} is missing).");
        var info = new ProcessStartInfo(path) { UseShellExecute = false, RedirectStandardError = true };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        return info;
    }

    private static InvalidOperationException AudioUnavailable() =>
        new("Couldn’t open the Linux sound devices. Check that PipeWire or PulseAudio is running and that the devices are connected.");

    private static void Stop(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill();
        }
        catch (InvalidOperationException) { }
    }

    private static string PulseName(string name)
    {
        if (name.Length == 0 || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')))
            throw new InvalidOperationException("Sound Relay couldn’t use this playback device’s system name.");
        return name;
    }

    private sealed class Session(AudioDevice[] devices, Action<string> interrupted) : IDisposable
    {
        private readonly List<uint> modules = [];
        private readonly CancellationTokenSource stopping = new();
        private Process? recorder;
        private Task reader = Task.CompletedTask;
        private Task watcher = Task.CompletedTask;
        private bool committed;
        private int stopped, reported;

        internal string Tag { get; } = Guid.NewGuid().ToString("N");

        internal void Load(string module, params string[] args)
        {
            string id = Pactl(["load-module", module, ..args]);
            if (!uint.TryParse(id, CultureInfo.InvariantCulture, out uint index)) throw AudioUnavailable();
            modules.Add(index);
        }

        internal void Route(AudioDevice source, string sink) =>
            Load("module-loopback", "source=" + PulseName(source.Id) + ".monitor", "sink=" + PulseName(sink),
                "source_dont_move=true", "sink_dont_move=true", "latency_msec=55",
                "sink_input_properties=media.name=SoundRelay-" + Tag);

        internal void Capture(string sink, AudioSamples samples)
        {
            var info = Command("parec", ["--raw", "--device=" + sink + ".monitor",
                "--format=float32le", "--rate=48000", "--channels=2", "--latency-msec=40", "--client-name=Sound Relay"]);
            info.RedirectStandardOutput = true;
            recorder = Process.Start(info) ?? throw AudioUnavailable();
            recorder.BeginErrorReadLine();
            reader = Read();
            async Task Read()
            {
                try
                {
                    var frame = new byte[FrameBytes];
                    while (true)
                    {
                        await recorder.StandardOutput.BaseStream.ReadExactlyAsync(frame, stopping.Token);
                        if (stopping.IsCancellationRequested) return;
                        samples(frame);
                    }
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
                catch (IOException) { Report(devices[0].Name); }
            }
        }

        internal IDisposable Commit()
        {
            watcher = WatchDevices();
            committed = true;
            return new ActiveSession(this);
        }

        private async Task WatchDevices()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            try
            {
                while (await timer.WaitForNextTickAsync(stopping.Token))
                {
                    using var sinks = PulseList("sinks");
                    var remaining = sinks.RootElement.EnumerateArray()
                        .Select(sink => sink.GetProperty("name").GetString()).ToHashSet(StringComparer.Ordinal);
                    var lost = devices.FirstOrDefault(device => !remaining.Contains(device.Id));
                    if (lost is null) continue;
                    Report(lost.Name);
                    return;
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
            catch (Exception ex) when (ex is InvalidOperationException or JsonException)
            {
                Report(devices[0].Name);
            }
        }

        private void Report(string device)
        {
            if (!stopping.IsCancellationRequested && Interlocked.Exchange(ref reported, 1) == 0)
                interrupted($"Lost audio on {device}. Check the connection and start again.");
        }

        public void Dispose()
        {
            if (!committed) Release();
        }

        private void Release()
        {
            if (Interlocked.Exchange(ref stopped, 1) != 0) return;
            stopping.Cancel();
            if (recorder is not null) Stop(recorder);
            try { Task.WhenAll(reader, watcher).GetAwaiter().GetResult(); }
            finally
            {
                recorder?.Dispose();
                stopping.Dispose();
                RemoveModules();
            }
        }

        private void RemoveModules()
        {
            if (modules.Count == 0) return;
            try
            {
                // PulseAudio's JSON module list omits the IDs needed to unload a route.
                var owned = Pactl("list", "short", "modules").Split('\n')
                    .Where(line => line.Contains(Tag, StringComparison.Ordinal))
                    .Select(line => line.Split('\t', 2)[0]).ToHashSet(StringComparer.Ordinal);
                foreach (uint module in modules.AsEnumerable().Reverse())
                {
                    string id = module.ToString(CultureInfo.InvariantCulture);
                    if (!owned.Contains(id)) continue;
                    try { Pactl("unload-module", id); }
                    catch (InvalidOperationException ex) { Trace.TraceWarning(ex.Message); }
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or JsonException)
            {
                Trace.TraceWarning(ex.Message);
            }
        }

        private sealed class ActiveSession(Session session) : IDisposable
        {
            public void Dispose() => session.Release();
        }
    }
}
