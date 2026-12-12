using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Concentus;
using Concentus.Enums;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace SoundRelay;

internal sealed class InternetStream : IAsyncDisposable
{
    private static readonly byte[] Ready = "ready"u8.ToArray();
    private static readonly byte[] CompactReady = "ready-compact"u8.ToArray();
    private static readonly byte[] OpusReady = "ready-opus"u8.ToArray();
    private static readonly byte[] Ping = "ping"u8.ToArray();
    private static readonly byte[] Ended = "ended"u8.ToArray();
    internal const int NonceSize = 12;
    internal const int TagSize = 16;
    private const int MaxListeners = 8;
    internal const int PasswordRounds = 600_000;
    private readonly byte[] salt = RandomNumberGenerator.GetBytes(32);
    private readonly byte[] proof;
    private readonly CancellationTokenSource ending = new();
    private readonly CancellationTokenSource stopHeartbeat = new();
    private readonly SemaphoreSlim slots = new(MaxListeners);
    private Channel<byte[]>[] listeners = [];
    private Channel<byte[]>[] opusListeners = [];
    private readonly AesGcm cipher;
    private IOpusEncoder? encoder;
    private readonly float[] opusSamples = new float[1920];
    private int opusOffset;
    private uint opusSequence;
    private Action<byte[]>? relay;
    private readonly object encryption = new();
    private readonly WebApplication app;
    private Task heartbeat = Task.CompletedTask;
    private volatile bool disposed;
    private volatile bool servedListeners;
    private volatile bool compactAudio;
    private int opusBitrate = 160_000;

    private InternetStream(string password, int port)
    {
        if (!IsValidPassword(password)) throw new ArgumentException("Use a password of 12 to 128 characters.", nameof(password));
        byte[] material = Rfc2898DeriveBytes.Pbkdf2(password, salt, PasswordRounds, HashAlgorithmName.SHA256, 64);
        try
        {
            cipher = new AesGcm(material.AsSpan(0, 32), TagSize);
            proof = Encoding.ASCII.GetBytes(Convert.ToHexString(material.AsSpan(32)));
        }
        finally { CryptographicOperations.ZeroMemory(material); }
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = "Production",
            Args = []
        });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Listen(IPAddress.Loopback, port);
            server.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(8);
            server.Limits.MaxRequestBodySize = 0;
            server.Limits.MaxConcurrentUpgradedConnections = MaxListeners;
        });

        app = builder.Build();
        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(15),
            KeepAliveTimeout = TimeSpan.FromSeconds(30)
        });
        app.Use(async (context, next) =>
        {
            var headers = context.Response.Headers;
            headers.CacheControl = "no-store";
            headers["Referrer-Policy"] = "no-referrer";
            headers["X-Content-Type-Options"] = "nosniff";
            headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; connect-src 'self'; form-action 'none'; frame-ancestors 'none'; base-uri 'none'";
            if (context.Request.Path == "/" || context.Request.Path == $"/s/{ReadinessId}")
                headers["X-Sound-Relay-Ready"] = ReadinessId;
            await next(context);
        });
        MapAsset("/", "index.html", "text/html; charset=utf-8");
        MapAsset($"/s/{ReadinessId}", "index.html", "text/html; charset=utf-8");
        MapAsset("/listener.js", "listener.js", "text/javascript; charset=utf-8");
        MapAsset("/playback.js", "playback.js", "text/javascript; charset=utf-8");
        MapAsset("/listener.css", "listener.css", "text/css; charset=utf-8");
        MapAsset("/icon.svg", "icon.svg", "image/svg+xml; charset=utf-8");
        app.MapMethods("/stream", ["GET", "CONNECT"], Listen);
        app.MapMethods($"/s/{ReadinessId}/stream", ["GET", "CONNECT"], Listen);
        app.MapGet($"/s/{ReadinessId}/status", () => disposed ? Results.StatusCode(410) : Results.NoContent());
    }

    internal Uri LocalAddress => new(app.Urls.Single());
    internal string ReadinessId { get; } = Guid.NewGuid().ToString("N");
    internal int ListenerCount => Volatile.Read(ref listeners).Length + Volatile.Read(ref opusListeners).Length;
    internal void UseCompactAudio() => compactAudio = true;
    internal void ConfigureQuality(AudioQuality quality, bool backup)
    {
        int bitrate = quality switch
        {
            AudioQuality.Music => 192_000,
            AudioQuality.LowBandwidth => 80_000,
            _ => backup ? 96_000 : 160_000
        };
        lock (encryption)
        {
            opusBitrate = bitrate;
            if (encoder is not null) encoder.Bitrate = bitrate;
        }
    }
    internal void AttachRelay(Action<byte[]> publish) => Volatile.Write(ref relay, publish);
    internal string RelayProof => Encoding.ASCII.GetString(proof);
    internal Uri Invite(Uri address) => new UriBuilder(address) { Fragment = Convert.ToHexStringLower(salt) }.Uri;
    internal static bool IsValidPassword(string password) =>
        password.Length is >= 12 and <= 128 && !string.IsNullOrWhiteSpace(password);

    internal static async Task<InternetStream> StartAsync(string password, CancellationToken cancellationToken = default, int port = 0)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var stream = new InternetStream(password, port);
        try
        {
            await stream.app.StartAsync(cancellationToken);
            stream.heartbeat = stream.SendHeartbeats();
            return stream;
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    internal void Publish(ReadOnlySpan<byte> data)
    {
        var recipients = Volatile.Read(ref listeners);
        var opusRecipients = Volatile.Read(ref opusListeners);
        var relayPublisher = Volatile.Read(ref relay);
        if ((recipients.Length == 0 && opusRecipients.Length == 0 && relayPublisher is null) || data.IsEmpty) return;
        if (data.Length % (StreamFormat.Channels * sizeof(float)) != 0) return;
        var samples = MemoryMarshal.Cast<byte, float>(data);
        if (samples.Length > StreamFormat.SampleRate * StreamFormat.Channels) return;
        if (opusRecipients.Length > 0 || relayPublisher is not null) PublishOpus(samples, opusRecipients, relayPublisher);
        if (recipients.Length == 0) return;

        bool compact = compactAudio;
        int pcmLength = compact ? (samples.Length + 2) / 4 * 2 : samples.Length * sizeof(short);
        byte[]? rented = null;
        Span<byte> pcm = pcmLength <= 4096
            ? stackalloc byte[pcmLength]
            : (rented = ArrayPool<byte>.Shared.Rent(pcmLength)).AsSpan(0, pcmLength);
        byte[] packet;
        try
        {
            if (compact)
            {
                for (int i = 0; i < pcm.Length; i += 2)
                {
                    int index = i * 2;
                    int next = Math.Min(index + 2, samples.Length - 2);
                    pcm[i] = EncodeMuLaw(ToPcm((samples[index] + samples[next]) * 0.5f));
                    pcm[i + 1] = EncodeMuLaw(ToPcm((samples[index + 1] + samples[next + 1]) * 0.5f));
                }
            }
            else
            {
                var destination = MemoryMarshal.Cast<byte, short>(pcm);
                for (int i = 0; i < destination.Length; i++) destination[i] = ToPcm(samples[i]);
            }

            lock (encryption)
            {
                if (disposed) return;
                packet = Encrypt(pcm);
            }
        }
        finally
        {
            if (rented is not null)
            {
                pcm.Clear();
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        foreach (var listener in recipients) listener.Writer.TryWrite(packet);
    }

    private byte[] Encrypt(ReadOnlySpan<byte> audio)
    {
        byte[] packet = GC.AllocateUninitializedArray<byte>(NonceSize + audio.Length + TagSize);
        Span<byte> nonce = packet.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        cipher.Encrypt(nonce, audio, packet.AsSpan(NonceSize, audio.Length), packet.AsSpan(NonceSize + audio.Length));
        return packet;
    }

    private void PublishOpus(ReadOnlySpan<float> samples, Channel<byte[]>[] recipients, Action<byte[]>? uplink)
    {
        lock (encryption)
        {
            if (disposed) return;
            if (encoder is null)
            {
                encoder = OpusCodecFactory.CreateEncoder(48000, 2, OpusApplication.OPUS_APPLICATION_AUDIO);
                encoder.Bitrate = opusBitrate;
                encoder.Complexity = 8;
                encoder.UseVBR = true;
                encoder.UseConstrainedVBR = true;
                encoder.ForceChannels = 2;
            }
            Span<byte> encoded = stackalloc byte[1279];
            foreach (float sample in samples)
            {
                opusSamples[opusOffset++] = float.IsNaN(sample) ? 0 : Math.Clamp(sample, -1f, 1f);
                if (opusOffset != opusSamples.Length) continue;
                opusOffset = 0;
                int length = encoder.Encode(opusSamples, 960, encoded[4..], encoded.Length - 4);
                BinaryPrimitives.WriteUInt32LittleEndian(encoded, opusSequence++);
                byte[] packet = Encrypt(encoded[..(length + 4)]);
                foreach (var listener in recipients) listener.Writer.TryWrite(packet);
                uplink?.Invoke(packet);
            }
        }
    }

    private static short ToPcm(float sample) =>
        float.IsNaN(sample) ? (short)0 : (short)Math.Clamp(sample * 32768, short.MinValue, short.MaxValue);

    private static byte EncodeMuLaw(short sample)
    {
        int magnitude = Math.Min(Math.Abs((int)sample), 32635) + 132;
        int exponent = BitOperations.Log2((uint)magnitude) - 7;
        int mantissa = (magnitude >> (exponent + 3)) & 15;
        return (byte)~((sample < 0 ? 128 : 0) | (exponent << 4) | mantissa);
    }

    private void MapAsset(string path, string name, string mime)
    {
        byte[] content = ReadAsset($"Listener.{name}");
        app.MapGet(path, () => Results.Bytes(content, mime));
    }

    internal static byte[] ReadAsset(string name)
    {
        using Stream asset = typeof(InternetStream).Assembly.GetManifestResourceStream($"SoundRelay.{name}")
            ?? throw new InvalidOperationException($"Missing listener asset {name}.");
        using var buffer = new MemoryStream();
        asset.CopyTo(buffer);
        return buffer.ToArray();
    }

    private async Task Listen(HttpContext context)
    {
        if (disposed)
        {
            context.Response.StatusCode = StatusCodes.Status410Gone;
            return;
        }
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (!slots.Wait(0))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        try
        {
            bool opus = context.Request.Query["audio"] == "opus";
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ending.Token, context.RequestAborted);
            using var hello = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            hello.CancelAfter(TimeSpan.FromSeconds(5));

            if (!await Authorized(socket, hello.Token))
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Invalid listening link", hello.Token);
                return;
            }

            var queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(24)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true
            });
            lock (encryption)
            {
                if (disposed) return;
                servedListeners = true;
                if (opus) Volatile.Write(ref opusListeners, [.. opusListeners, queue]);
                else Volatile.Write(ref listeners, [.. listeners, queue]);
            }
            try
            {
                await socket.SendAsync((opus ? OpusReady : compactAudio ? CompactReady : Ready).AsMemory(), WebSocketMessageType.Text, true, lifetime.Token);
                var send = SendAudio(socket, queue.Reader, lifetime.Token);
                // Listeners only receive audio. An incoming message or close ends this connection.
                var receive = socket.ReceiveAsync(new byte[1].AsMemory(), lifetime.Token).AsTask();
                if (await Task.WhenAny(send, receive) == send && disposed)
                {
                    try { await receive.WaitAsync(TimeSpan.FromSeconds(2), lifetime.Token); }
                    catch (TimeoutException) { }
                }
                await lifetime.CancelAsync();
                await Task.WhenAll(send, receive);
            }
            finally
            {
                lock (encryption)
                {
                    if (opus) Volatile.Write(ref opusListeners, opusListeners.Where(listener => listener != queue).ToArray());
                    else Volatile.Write(ref listeners, listeners.Where(listener => listener != queue).ToArray());
                }
                queue.Writer.TryComplete();
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally
        {
            slots.Release();
        }
    }

    private async Task<bool> Authorized(WebSocket socket, CancellationToken cancellationToken)
    {
        byte[] received = new byte[proof.Length];
        int count = 0;
        while (count < received.Length)
        {
            var message = await socket.ReceiveAsync(received.AsMemory(count), cancellationToken);
            if (message.MessageType != WebSocketMessageType.Text || message.Count == 0) return false;
            count += message.Count;
            if (message.EndOfMessage)
                return count == proof.Length && CryptographicOperations.FixedTimeEquals(received, proof);
        }
        return false;
    }

    private async Task SendAudio(WebSocket socket, ChannelReader<byte[]> queue, CancellationToken cancellationToken)
    {
        await foreach (var packet in queue.ReadAllAsync(cancellationToken))
        {
            if (disposed || ReferenceEquals(packet, Ended))
            {
                await socket.SendAsync(Ended.AsMemory(), WebSocketMessageType.Text, true, cancellationToken);
                if (socket.State == WebSocketState.Open)
                    await socket.CloseOutputAsync((WebSocketCloseStatus)4001, "Sharing ended", cancellationToken);
                return;
            }
            var kind = ReferenceEquals(packet, Ping) ? WebSocketMessageType.Text : WebSocketMessageType.Binary;
            await socket.SendAsync(packet.AsMemory(), kind, true, cancellationToken);
        }
    }

    private async Task SendHeartbeats()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            while (await timer.WaitForNextTickAsync(stopHeartbeat.Token))
            {
                foreach (var listener in Volatile.Read(ref listeners)) listener.Writer.TryWrite(Ping);
                foreach (var listener in Volatile.Read(ref opusListeners)) listener.Writer.TryWrite(Ping);
            }
        }
        catch (OperationCanceledException) when (stopHeartbeat.IsCancellationRequested) { }
    }

    public ValueTask DisposeAsync() => StopAsync(advertiseEnd: false);

    internal async ValueTask StopAsync(bool advertiseEnd, bool slowTunnel = false)
    {
        lock (encryption)
        {
            if (disposed) return;
            disposed = true;
            cipher.Dispose();
            encoder?.Dispose();
            Array.Clear(opusSamples);
            CryptographicOperations.ZeroMemory(proof);
        }

        await stopHeartbeat.CancelAsync();
        await heartbeat;
        stopHeartbeat.Dispose();
        foreach (var listener in Volatile.Read(ref listeners).Concat(Volatile.Read(ref opusListeners)))
        {
            listener.Writer.TryWrite(Ended);
            listener.Writer.TryComplete();
        }
        // Give external listeners time to query the status if the tunnel drops the final frame.
        if (advertiseEnd && servedListeners) await Task.Delay(TimeSpan.FromSeconds(slowTunnel ? 24 : 9));
        else for (int i = 0; i < 100 && ListenerCount > 0; i++) await Task.Delay(20);
        await ending.CancelAsync();
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await app.StopAsync(limit.Token);
        }
        finally
        {
            await app.DisposeAsync();
            slots.Dispose();
            ending.Dispose();
        }
    }
}
