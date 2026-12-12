namespace SoundRelay;

internal sealed record AudioDevice(string Id, string Name);
internal sealed record AudioSnapshot(AudioDevice? DefaultOutput, IReadOnlyList<AudioDevice> Devices);
internal delegate void AudioSamples(ReadOnlySpan<byte> samples);

internal static class StreamFormat
{
    internal const int Channels = 2;
    internal const int SampleRate = 48000;
}

internal interface IAudioSystem
{
    AudioSnapshot Discover();
    IDisposable Start(AudioDevice source, AudioDevice[] outputs, Action<string> interrupted);
    IDisposable Capture(AudioDevice source, AudioSamples samples, Action<string> interrupted);
}
