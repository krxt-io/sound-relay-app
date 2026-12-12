using System.Runtime.InteropServices;
using SoundRelay;
using static Program;

internal static class BufferChecks
{
    internal static void Run()
    {
        var relay = new RelayBuffer();
        byte[] block = new byte[480 * 8];
        relay.Write(Stereo(0.4f, -0.2f, 480));
        Check(relay.Read(block) == block.Length && block.All(value => value == 0), "Prefill must return silence.");
        relay.Write(Stereo(0.4f, -0.2f, 1920));
        relay.Read(block);
        Check(Matches(block.AsSpan(96 * 8), 0.4f, -0.2f), "Stereo channels must survive buffering.");
        Check(Matches(block.AsSpan(0, 8), 0, 0), "The first sample should start at silence.");
        Pass("Buffer prefills with silence and preserves independent stereo channels");

        for (int n = 0; n < 8; n++) relay.Read(block);
        Check(block.All(value => value == 0), "An empty queue must return silence.");
        relay.Write(Stereo(0.15f, 0.25f, 2400));
        relay.Read(block);
        Check(Matches(block.AsSpan(96 * 8), 0.15f, 0.25f), "Audio should recover from a source pause.");
        Pass("Buffer resumes after silence");

        relay.Write(Stereo(-0.5f, 0.6f, 12000));
        byte[] padded = Enumerable.Repeat((byte)0xFF, block.Length + 16).ToArray();
        relay.Read(padded, 8, block.Length);
        Check(Matches(padded.AsSpan(8, 8), 0.15f, 0.25f), "An overflow should start its transition at the last played sample.");
        Check(Matches(padded.AsSpan(8 + 96 * 8, block.Length - 96 * 8), -0.5f, 0.6f), "Overflow should retain recent samples.");
        Check(padded.Take(8).Concat(padded.TakeLast(8)).All(value => value == 0xFF), "Read respected the requested slice.");
        Pass("Buffer drops stale audio and respects read offsets");

        foreach (int direction in new[] { -1, 1 })
        {
            var drifting = new RelayBuffer();
            drifting.Write(Stereo(0.1f, -0.4f, 1920));
            for (int n = 0; n < 6000; n++)
            {
                drifting.Write(Stereo(0.1f, -0.4f, 480 + direction * (n % 3 == 0 ? 1 : 0)));
                drifting.Read(block);
                Check(Matches(block.AsSpan(n == 0 ? 96 * 8 : 0), 0.1f, -0.4f), $"Clock correction underrun at block {n}, direction {direction}.");
            }
        }
        Pass("Buffer handles faster and slower output clocks for a simulated minute");
    }

    private static bool Matches(ReadOnlySpan<byte> bytes, float left, float right)
    {
        var samples = MemoryMarshal.Cast<byte, float>(bytes);
        for (int i = 0; i < samples.Length; i += 2)
            if (samples[i] != left || samples[i + 1] != right) return false;
        return true;
    }

    private static byte[] Stereo(float left, float right, int frames)
    {
        var bytes = new byte[frames * 8];
        var floats = MemoryMarshal.Cast<byte, float>(bytes.AsSpan());
        for (int i = 0; i < floats.Length; i += 2)
        {
            floats[i] = left;
            floats[i + 1] = right;
        }
        return bytes;
    }
}
