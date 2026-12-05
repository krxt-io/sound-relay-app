using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace SoundRelay;

internal sealed record AudioDevice(string Id, string Name);
internal sealed record AudioSnapshot(AudioDevice? DefaultOutput, IReadOnlyList<AudioDevice> Devices);
internal delegate void AudioSamples(ReadOnlySpan<byte> samples);

internal interface IAudioSystem
{
    AudioSnapshot Discover();
    IDisposable Start(AudioDevice source, AudioDevice[] outputs, Action<string> interrupted);
    IDisposable Capture(AudioDevice source, AudioSamples samples, Action<string> interrupted);
}

internal sealed class WindowsAudioSystem : IAudioSystem
{
    public AudioSnapshot Discover()
    {
        using var enumerator = new MMDeviceEnumerator();
        using var primary = enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
            ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
            : null;
        string? primaryId = primary?.ID;
        var endpoints = new List<AudioDevice>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (device) endpoints.Add(new(device.ID, device.FriendlyName));
        }
        return new AudioSnapshot(endpoints.FirstOrDefault(device => device.Id == primaryId),
            endpoints.OrderBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase).ToArray());
    }

    public IDisposable Capture(AudioDevice source, AudioSamples samples, Action<string> interrupted)
    {
        using var enumerator = new MMDeviceEnumerator();
        CaptureSession? session = null;
        try
        {
            session = new CaptureSession(enumerator.GetDevice(source.Id));
            session.Start(samples, () => interrupted(Lost(source.Name)));
            return session;
        }
        catch (Exception ex)
        {
            session?.Dispose();
            throw new InvalidOperationException($"Couldn’t open {source.Name}. Check its connection in Windows Sound.", ex);
        }
    }

    public IDisposable Start(AudioDevice source, AudioDevice[] outputs, Action<string> interrupted)
    {
        if (outputs.Length == 0 || outputs.Any(device => device.Id == source.Id) ||
            outputs.Select(device => device.Id).Distinct().Count() != outputs.Length)
            throw new ArgumentException("Select one or more distinct additional outputs.", nameof(outputs));

        using var enumerator = new MMDeviceEnumerator();
        var session = new MirrorSession(interrupted);
        string deviceName = source.Name;

        try
        {
            foreach (var output in outputs)
            {
                deviceName = output.Name;
                var endpoint = enumerator.GetDevice(output.Id);
                WasapiPlayer player;
                try
                {
                    player = new WasapiPlayerBuilder().WithDevice(endpoint).WithLatency(35).Build();
                }
                catch
                {
                    endpoint.Dispose();
                    throw;
                }

                var buffer = new RelayBuffer();
                session.Outputs.Add((endpoint, player, buffer));
                player.PlaybackStopped += (_, _) => session.Interrupted(Lost(output.Name));
                player.Init(buffer);
                player.Play();
            }

            deviceName = source.Name;
            session.Capture = Capture(source, session.Write, session.Interrupted);
            return session;
        }
        catch (Exception ex)
        {
            session.Dispose();
            throw new InvalidOperationException($"Couldn’t open {deviceName}. Check its connection in Windows Sound.", ex);
        }
    }

    private static string Lost(string name) => $"Lost audio on {name}. Check the connection and start again.";

    private sealed class CaptureSession(MMDevice device) : IDisposable
    {
        private WasapiRecorder? recorder;
        private int stopped;

        internal void Start(AudioSamples samples, Action interrupted)
        {
            recorder = new WasapiRecorderBuilder().WithDevice(device).WithLoopbackCapture()
                .WithFormat(WaveFormat.CreateIeeeFloatWaveFormat(RelayBuffer.SampleRate, RelayBuffer.Channels))
                .WithBufferLength(30).Build();
            recorder.DataAvailable += (data, _, _, _) => samples(data);
            recorder.RecordingStopped += (_, _) =>
            {
                if (Volatile.Read(ref stopped) == 0) interrupted();
            };
            recorder.StartRecording();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref stopped, 1) != 0) return;
            try { recorder?.Dispose(); }
            finally { device.Dispose(); }
        }
    }

    private sealed class MirrorSession(Action<string> interrupted) : IDisposable
    {
        private int ended;
        internal IDisposable? Capture { get; set; }
        internal List<(MMDevice Device, WasapiPlayer Player, RelayBuffer Buffer)> Outputs { get; } = [];

        internal void Write(ReadOnlySpan<byte> samples)
        {
            foreach (var output in Outputs) output.Buffer.Write(samples);
        }

        internal void Interrupted(string message)
        {
            if (Interlocked.CompareExchange(ref ended, 1, 0) == 0)
                interrupted(message);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref ended, 2) == 2) return;
            Release(Capture);
            foreach (var output in Outputs)
            {
                Release(output.Player);
                Release(output.Device);
            }
        }

        private static void Release(IDisposable? resource)
        {
            try { resource?.Dispose(); }
            catch (Exception ex) { System.Diagnostics.Trace.TraceWarning(ex.ToString()); }
        }
    }
}
