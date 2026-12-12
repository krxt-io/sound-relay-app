using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Concentus;
using SoundRelay;
using static Program;

internal static class AudioQualityChecks
{
    internal static async Task RunAsync()
    {
        var music = await Measure(AudioQuality.Music, backup: false);
        var automatic = await Measure(AudioQuality.Automatic, backup: false);
        var backup = await Measure(AudioQuality.Automatic, backup: true);
        var low = await Measure(AudioQuality.LowBandwidth, backup: false);
        Check(music.Rate > automatic.Rate && automatic.Rate > backup.Rate && backup.Rate > low.Rate,
            "The quality choices must produce different measured Opus rates in order.");
        Check(music.LeftSeparation > 4 && music.RightSeparation > 4,
            "The music setting must preserve separate high-frequency content in both stereo channels.");
        Pass($"Stereo Opus payload measured music {music.Rate:F0}, automatic {automatic.Rate:F0}, backup {backup.Rate:F0}, and low bandwidth {low.Rate:F0} kbps");
    }

    private static async Task<(double Rate, double LeftSeparation, double RightSeparation)> Measure(AudioQuality quality, bool backup)
    {
        await using var stream = await InternetStream.StartAsync(InternetChecks.TestPassword);
        stream.ConfigureQuality(quality, backup);
        var packets = new List<byte[]>();
        stream.AttachRelay(packets.Add);
        const int count = 64;
        const int frames = 960;
        var samples = new float[frames * 2];
        for (int block = 0; block < count; block++)
        {
            for (int frame = 0; frame < frames; frame++)
            {
                double time = (block * frames + frame) / 48000.0;
                samples[frame * 2] = (float)(0.18 * Math.Sin(2 * Math.PI * 8700 * time) + 0.10 * Math.Sin(2 * Math.PI * 730 * time));
                samples[frame * 2 + 1] = (float)(0.18 * Math.Sin(2 * Math.PI * 11000 * time) + 0.10 * Math.Sin(2 * Math.PI * 1170 * time));
            }
            stream.Publish(MemoryMarshal.AsBytes(samples.AsSpan(0, 574)));
            stream.Publish(MemoryMarshal.AsBytes(samples.AsSpan(574)));
        }
        Check(packets.Count == count, "Uneven callbacks must still produce one timestamped Opus packet per 20 ms.");

        var salt = Convert.FromHexString(stream.Invite(stream.LocalAddress).Fragment[1..]);
        byte[] material = Rfc2898DeriveBytes.Pbkdf2(InternetChecks.TestPassword, salt, InternetStream.PasswordRounds, HashAlgorithmName.SHA256, 64);
        using var cipher = new AesGcm(material.AsSpan(0, 32), InternetStream.TagSize);
        CryptographicOperations.ZeroMemory(material);
        using var decoder = OpusCodecFactory.CreateDecoder(48000, 2);
        var decoded = new float[frames * 2];
        double leftTone = 0, leftLeak = 0, rightTone = 0, rightLeak = 0;
        int bytes = 0;
        for (int i = 0; i < packets.Count; i++)
        {
            byte[] packet = packets[i];
            int length = packet.Length - InternetStream.NonceSize - InternetStream.TagSize;
            byte[] audio = new byte[length];
            cipher.Decrypt(packet.AsSpan(0, InternetStream.NonceSize), packet.AsSpan(InternetStream.NonceSize, length),
                packet.AsSpan(InternetStream.NonceSize + length), audio);
            Check(BinaryPrimitives.ReadUInt32LittleEndian(audio) == i, "The audio timestamp must advance by one frame.");
            Check(decoder.Decode(audio.AsSpan(4), decoded, frames, false) == frames, "A packet must decode into a full stereo frame.");
            if (i < 8) continue;
            bytes += length - 4;
            leftTone += Energy(decoded, 0, 8700);
            leftLeak += Energy(decoded, 0, 11000);
            rightTone += Energy(decoded, 1, 11000);
            rightLeak += Energy(decoded, 1, 8700);
        }
        return (bytes * 8 / ((count - 8) * 20.0), leftTone / Math.Max(1e-10, leftLeak), rightTone / Math.Max(1e-10, rightLeak));
    }

    private static double Energy(float[] stereo, int channel, int frequency)
    {
        double cosine = 0, sine = 0;
        for (int i = 0; i < stereo.Length / 2; i++)
        {
            var phase = 2 * Math.PI * frequency * i / 48000;
            cosine += stereo[i * 2 + channel] * Math.Cos(phase);
            sine += stereo[i * 2 + channel] * Math.Sin(phase);
        }
        return cosine * cosine + sine * sine;
    }
}
