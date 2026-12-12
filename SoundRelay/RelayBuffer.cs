using System.Runtime.InteropServices;
using NAudio.Wave;

namespace SoundRelay;

internal sealed class RelayBuffer : IWaveProvider
{
    internal const int Channels = StreamFormat.Channels;
    internal const int SampleRate = StreamFormat.SampleRate;
    private const int Prefill = SampleRate * 32 / 1000;
    private const int Capacity = SampleRate * 220 / 1000;
    private const int FadeFrames = SampleRate * 2 / 1000;
    private readonly float[] ring = new float[Capacity * Channels];
    private readonly object gate = new();
    private int head, available;
    private double fraction;
    private bool playing;
    private bool discontinuity;
    private float lastLeft, lastRight, fadeLeft, fadeRight;
    private int fade;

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
                discontinuity = true;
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
            if ((!playing && available >= target) || (playing && discontinuity))
            {
                playing = true;
                discontinuity = false;
                BeginFade();
            }

            // Independent device clocks drift. Nudge consumption toward the buffer watermark.
            double step = 1 + Math.Clamp((available - target) / (double)SampleRate / 4, -0.004, 0.004);
            for (int frame = 0; frame < frames; frame++)
            {
                if (playing && available < 2)
                {
                    Advance(available);
                    fraction = 0;
                    playing = false;
                    BeginFade();
                }

                if (!playing && fade == 0) break;
                float left = 0, right = 0;
                if (playing)
                {
                    int current = head * Channels;
                    int next = ((head + 1) % Capacity) * Channels;
                    left = ring[current] + (ring[next] - ring[current]) * (float)fraction;
                    right = ring[current + 1] + (ring[next + 1] - ring[current + 1]) * (float)fraction;

                    fraction += step;
                    int consumed = (int)fraction;
                    Advance(consumed);
                    fraction -= consumed;
                }
                if (fade > 0)
                {
                    float blend = fade-- / (float)FadeFrames;
                    left = fadeLeft * blend + left * (1 - blend);
                    right = fadeRight * blend + right * (1 - blend);
                }
                samples[frame * Channels] = lastLeft = left;
                samples[frame * Channels + 1] = lastRight = right;
            }
        }

        return destination.Length;
    }

    private void BeginFade()
    {
        fade = FadeFrames;
        fadeLeft = lastLeft;
        fadeRight = lastRight;
    }

    private void Advance(int frames)
    {
        head = (head + frames) % Capacity;
        available -= frames;
    }
}
