using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace SoundRelay;

internal sealed class InternetStream : IAsyncDisposable
{
    private static readonly byte[] Ready = "ready"u8.ToArray();
    private static readonly byte[] Ping = "ping"u8.ToArray();
    private static readonly byte[] Ended = "ended"u8.ToArray();
    internal const int NonceSize = 12;
    internal const int TagSize = 16;
    private const int MaxListeners = 8;
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
    private readonly byte[] proof;
    private readonly CancellationTokenSource ending = new();
    private readonly CancellationTokenSource stopHeartbeat = new();
    private readonly SemaphoreSlim slots = new(MaxListeners);
    private readonly ConcurrentDictionary<Channel<byte[]>, byte> listeners = new();
    private readonly AesGcm cipher;
    private readonly object encryption = new();
    private readonly WebApplication app;
    private Task heartbeat = Task.CompletedTask;
    private bool disposed;

    private InternetStream()
    {
        proof = Encoding.ASCII.GetBytes(Convert.ToHexString(SHA256.HashData(key)));
        cipher = new AesGcm(key, TagSize);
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
            server.Listen(IPAddress.Loopback, 0);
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
            headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; connect-src 'self' wss: ws:; frame-ancestors 'none'; base-uri 'none'";
            if (context.Request.Path == "/") headers["X-Sound-Relay-Ready"] = ReadinessId;
            await next(context);
        });
        MapAsset("/", "index.html", "text/html; charset=utf-8");
        MapAsset("/listener.js", "listener.js", "text/javascript; charset=utf-8");
        MapAsset("/listener.css", "listener.css", "text/css; charset=utf-8");
        MapAsset("/icon.svg", "icon.svg", "image/svg+xml; charset=utf-8");
        app.MapGet("/stream", Listen);
    }

    internal Uri LocalAddress => new(app.Urls.Single());
    internal string ReadinessId { get; } = Guid.NewGuid().ToString("N");
    internal int ListenerCount => listeners.Count;
    internal Uri Invite(Uri address) => new UriBuilder(address) { Fragment = Convert.ToHexStringLower(key) }.Uri;

    internal static async Task<InternetStream> StartAsync(CancellationToken cancellationToken = default)
    {
        var stream = new InternetStream();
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
        if (listeners.IsEmpty || data.IsEmpty) return;
        var samples = MemoryMarshal.Cast<byte, float>(data);
        if (samples.Length == 0 || samples.Length % RelayBuffer.Channels != 0 ||
            samples.Length > RelayBuffer.SampleRate * RelayBuffer.Channels) return;

        var pcm = new byte[samples.Length * sizeof(short)];
        var destination = MemoryMarshal.Cast<byte, short>(pcm.AsSpan());
        for (int i = 0; i < destination.Length; i++)
        {
            float sample = samples[i];
            destination[i] = float.IsNaN(sample) ? (short)0 : (short)Math.Clamp(sample * 32768, short.MinValue, short.MaxValue);
        }

        byte[] packet = new byte[NonceSize + pcm.Length + TagSize];
        Span<byte> nonce = packet.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        lock (encryption)
        {
            if (disposed) return;
            cipher.Encrypt(nonce, pcm, packet.AsSpan(NonceSize, pcm.Length), packet.AsSpan(NonceSize + pcm.Length));
        }

        foreach (var listener in listeners.Keys) listener.Writer.TryWrite(packet);
    }

    private void MapAsset(string path, string name, string mime)
    {
        using Stream asset = typeof(InternetStream).Assembly.GetManifestResourceStream($"SoundRelay.Listener.{name}")
            ?? throw new InvalidOperationException($"Missing listener asset {name}.");
        using var buffer = new MemoryStream();
        asset.CopyTo(buffer);
        byte[] content = buffer.ToArray();
        app.MapGet(path, () => Results.Bytes(content, mime));
    }

    private async Task Listen(HttpContext context)
    {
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
                listeners.TryAdd(queue, 0);
            }
            try
            {
                await socket.SendAsync(Ready.AsMemory(), WebSocketMessageType.Text, true, lifetime.Token);
                var send = SendAudio(socket, queue.Reader, lifetime.Token);
                // Listeners only receive audio. An incoming message or close ends this connection.
                var receive = socket.ReceiveAsync(new byte[1].AsMemory(), lifetime.Token).AsTask();
                await Task.WhenAny(send, receive);
                await lifetime.CancelAsync();
                await Task.WhenAll(send, receive);
            }
            finally
            {
                listeners.TryRemove(queue, out _);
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

    private static async Task SendAudio(WebSocket socket, ChannelReader<byte[]> queue, CancellationToken cancellationToken)
    {
        await foreach (var packet in queue.ReadAllAsync(cancellationToken))
        {
            if (ReferenceEquals(packet, Ping) || ReferenceEquals(packet, Ended))
            {
                await socket.SendAsync(packet.AsMemory(), WebSocketMessageType.Text, true, cancellationToken);
                if (ReferenceEquals(packet, Ended)) return;
            }
            else await socket.SendAsync(packet.AsMemory(), WebSocketMessageType.Binary, true, cancellationToken);
        }
    }

    private async Task SendHeartbeats()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(stopHeartbeat.Token))
                foreach (var listener in listeners.Keys) listener.Writer.TryWrite(Ping);
        }
        catch (OperationCanceledException) when (stopHeartbeat.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        lock (encryption)
        {
            if (disposed) return;
            disposed = true;
            cipher.Dispose();
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(proof);
        }

        await stopHeartbeat.CancelAsync();
        await heartbeat;
        stopHeartbeat.Dispose();
        foreach (var listener in listeners.Keys)
        {
            listener.Writer.TryWrite(Ended);
            listener.Writer.TryComplete();
        }
        // Give active listeners a chance to distinguish a stop from a network interruption.
        for (int i = 0; i < 25 && !listeners.IsEmpty; i++) await Task.Delay(20);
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
