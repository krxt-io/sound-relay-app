using System.Runtime.InteropServices;
using NAudio.Wave;

namespace SoundRelay;

internal sealed class RelayBuffer : IWaveProvider
{
    internal const int Channels = 2;
    internal const int SampleRate = 48000;
    private const int Prefill = SampleRate * 32 / 1000;
    private const int Capacity = SampleRate * 220 / 1000;
    private readonly float[] ring = new float[Capacity * Channels];
    private readonly object gate = new();
    private int head, available;
    private double fraction;
    private bool playing;

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, Channels);

    internal void Write(ReadOnlySpan<byte> bytes)
    {
        var samples = MemoryMarshal.Cast<byte, float>(bytes);
        int frames = samples.Length / Channels;
        if (frames == 0) return;

        lock (gate)
        {
            // Drop stale audio after a prolonged device stall.
            if (available + frames > Capacity)
            {
                Advance(available);
                fraction = 0;
                frames = Math.Min(frames, Capacity);
                samples = samples[^(frames * Channels)..];
            }

            int tail = (head + available) % Capacity;
            int first = Math.Min(frames, Capacity - tail) * Channels;
            samples[..first].CopyTo(ring.AsSpan(tail * Channels));
            samples.Slice(first, frames * Channels - first).CopyTo(ring);
            available += frames;
        }
    }

    public int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public int Read(Span<byte> destination)
    {
        destination.Clear();
        var samples = MemoryMarshal.Cast<byte, float>(destination);
        int frames = samples.Length / Channels;
        if (frames == 0) return destination.Length;

        lock (gate)
        {
            int target = Math.Min(Capacity, Math.Max(Prefill, frames + SampleRate / 100));
            if (!playing && available < target) return destination.Length;
            playing = true;

            // Independent device clocks drift. Nudge consumption toward the buffer watermark.
            double step = 1 + Math.Clamp((available - target) / (double)SampleRate / 4, -0.004, 0.004);
            for (int frame = 0; frame < frames; frame++)
            {
                if (available < 2)
                {
                    Advance(available);
                    fraction = 0;
                    playing = false;
                    break;
                }

                int next = (head + 1) % Capacity;
                for (int channel = 0; channel < Channels; channel++)
                {
                    float current = ring[head * Channels + channel];
                    float following = ring[next * Channels + channel];
                    samples[frame * Channels + channel] = current + (following - current) * (float)fraction;
                }

                fraction += step;
                int consumed = (int)fraction;
                Advance(consumed);
                fraction -= consumed;
            }
        }

        return destination.Length;
    }

    private void Advance(int frames)
    {
        head = (head + frames) % Capacity;
        available -= frames;
    }
}
