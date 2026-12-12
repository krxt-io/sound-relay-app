using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.Extensions.Caching.Memory;

const int maximumPacket = 1307;
if (args is ["--healthcheck"])
{
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
    try
    {
        using var response = await http.GetAsync("http://127.0.0.1:8080/healthz");
        return response.IsSuccessStatusCode ? 0 : 1;
    }
    catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { return 1; }
}

string? token = Environment.GetEnvironmentVariable("SOUND_RELAY_HOSTED_TOKEN");
string? tokenFile = Environment.GetEnvironmentVariable("SOUND_RELAY_HOSTED_TOKEN_FILE");
if (!string.IsNullOrWhiteSpace(tokenFile))
{
    if (!string.IsNullOrEmpty(token))
        throw new InvalidOperationException("Configure the publishing token through either the environment or a file.");
    using var file = File.OpenRead(tokenFile);
    if (file.Length > 256) throw new InvalidOperationException("The publishing token file is too large.");
    using var reader = new StreamReader(file);
    token = reader.ReadToEnd().TrimEnd('\r', '\n');
}
if (token is null || token.Length != 64 || !token.All(Uri.IsHexDigit))
    throw new InvalidOperationException("Set SOUND_RELAY_HOSTED_TOKEN to 64 random hexadecimal characters.");
byte[] publisherAuthorization = Encoding.ASCII.GetBytes("Bearer " + token);
int maxRooms = Limit("SOUND_RELAY_MAX_ROOMS", 32, 512);
int maxPerRoom = Limit("SOUND_RELAY_MAX_LISTENERS_PER_ROOM", 8, 4096);
int maxListeners = Limit("SOUND_RELAY_MAX_LISTENERS", 256, 8192);
if (maxPerRoom > maxListeners)
    throw new InvalidOperationException("The per-room listener limit cannot exceed the server listener limit.");
const int handshakeReserve = 32;
var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.UseKestrelHttpsConfiguration();
builder.WebHost.ConfigureKestrel(server =>
{
    server.AddServerHeader = false;
    server.Limits.MaxRequestBodySize = 0;
    server.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
    server.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(8);
    server.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(30);
    server.Limits.MaxConcurrentConnections = maxRooms + maxListeners + handshakeReserve + 192;
    server.Limits.MaxConcurrentUpgradedConnections = maxRooms + maxListeners + handshakeReserve;
});
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(10));
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options => options.SingleLine = true);
builder.Logging.AddFilter((category, level) =>
    category == "SoundRelay.Server" || category == "Microsoft.Hosting.Lifetime");
var app = builder.Build();
var shutdown = app.Lifetime.ApplicationStopping;
var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("SoundRelay.Server");
using var telemetry = new Meter("SoundRelay.Server");
var opened = telemetry.CreateCounter<long>("soundrelay.shares.opened");
var rejected = telemetry.CreateCounter<long>("soundrelay.connections.rejected");
var dropped = telemetry.CreateCounter<long>("soundrelay.audio.frames_dropped");
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(5), KeepAliveTimeout = TimeSpan.FromSeconds(7) });
app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers.CacheControl = "no-store";
    headers["Referrer-Policy"] = "no-referrer";
    headers["X-Content-Type-Options"] = "nosniff";
    headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; connect-src 'self'; form-action 'none'; frame-ancestors 'none'; base-uri 'none'";
    await next(context);
});

var shares = new ConcurrentDictionary<string, Share>();
using var endedShares = new MemoryCache(new MemoryCacheOptions { SizeLimit = 8192 });
telemetry.CreateObservableGauge("soundrelay.shares.active", () => shares.Count);
telemetry.CreateObservableGauge("soundrelay.listeners.active", () => shares.Values.Sum(share => share.Listeners.Count));
using var roomSlots = new SemaphoreSlim(maxRooms);
using var listenerSlots = new SemaphoreSlim(maxListeners);
app.MapGet("/healthz", () => shutdown.IsCancellationRequested ? Results.StatusCode(503) : Results.NoContent());
var page = Asset("index.html");
app.MapGet("/s/{id}", (string id) => IsSessionId(id) && shares.ContainsKey(id)
    ? Results.Bytes(page, "text/html; charset=utf-8") : Results.NotFound());
app.MapGet("/s/{id}/status", (string id) => !IsSessionId(id) ? Results.NotFound() :
    endedShares.TryGetValue(id, out _) ? Results.StatusCode(410) :
    shares.ContainsKey(id) ? Results.NoContent() : Results.NotFound());
foreach (var (name, type) in new[]
{
    ("listener.js", "text/javascript"), ("playback.js", "text/javascript"), ("listener.css", "text/css"), ("icon.svg", "image/svg+xml")
})
{
    var content = Asset(name);
    app.MapGet("/" + name, () => Results.Bytes(content, type));
}

app.MapMethods("/s/{id}/publish", ["GET", "CONNECT"], async (string id, HttpContext context) =>
{
    var authorization = context.Request.Headers.Authorization.ToString();
    if (!IsSessionId(id) || !context.WebSockets.IsWebSocketRequest || context.Request.Headers.ContainsKey("Origin") ||
        authorization.Length != publisherAuthorization.Length ||
        !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(authorization), publisherAuthorization))
    {
        rejected.Add(1, new KeyValuePair<string, object?>("reason", "publisher-auth"));
        context.Response.StatusCode = 403;
        return;
    }
    if (endedShares.TryGetValue(id, out _))
    {
        context.Response.StatusCode = 410;
        return;
    }
    if (shutdown.IsCancellationRequested || !roomSlots.Wait(0))
    {
        rejected.Add(1, new KeyValuePair<string, object?>("reason", "room-capacity"));
        context.Response.StatusCode = 503;
        return;
    }

    Share? share = null;
    bool ended = false;
    try
    {
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var auth = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, shutdown);
        auth.CancelAfter(TimeSpan.FromSeconds(5));
        byte[] proof = new byte[64];
        var introduction = await Read(socket, proof, auth.Token);
        if (introduction is not { Kind: WebSocketMessageType.Text, Count: 64 } ||
            !Encoding.ASCII.GetString(proof).All(Uri.IsHexDigit)) return;

        var pending = new Share(proof, maxPerRoom);
        if (!shares.TryAdd(id, pending)) return;
        if (endedShares.TryGetValue(id, out _))
        {
            shares.TryRemove(id, out _);
            pending.Finish(ended: true);
            return;
        }
        share = pending;
        opened.Add(1);
        await Send(socket, "ready", auth.Token);
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, shutdown);
        var receive = ReceiveAudio();
        var counts = SendCounts();
        await Task.WhenAny(receive, counts);
        await connection.CancelAsync();
        try { await Task.WhenAll(receive, counts); }
        catch (OperationCanceledException) when (connection.IsCancellationRequested) { }
        if (ended)
        {
            RememberEnd(id);
            shares.TryRemove(id, out _);
            pending.Finish(ended: true);
            share = null;
            using var acknowledgement = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, shutdown);
            acknowledgement.CancelAfter(TimeSpan.FromSeconds(1));
            await Send(socket, "stopped", acknowledgement.Token);
        }

        async Task ReceiveAudio()
        {
            byte[] buffer = new byte[maximumPacket];
            long rateWindow = Environment.TickCount64;
            int sent = 0;
            while (true)
            {
                var packet = await Read(socket, buffer, connection.Token);
                if (packet.Kind == WebSocketMessageType.Text && buffer.AsSpan(0, packet.Count).SequenceEqual("ended"u8))
                {
                    ended = true;
                    return;
                }
                if (packet.Kind != WebSocketMessageType.Binary || packet.Count < 33) return;
                long now = Environment.TickCount64;
                if (now - rateWindow >= 1000) { rateWindow = now; sent = 0; }
                if (++sent > 120) return;
                var data = buffer.AsSpan(0, packet.Count).ToArray();
                foreach (var listener in pending.Listeners.Keys) listener.Writer.TryWrite(data);
            }
        }

        async Task SendCounts()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            int tick = 0;
            while (await timer.WaitForNextTickAsync(connection.Token))
            {
                await Send(socket, pending.Listeners.Count.ToString(CultureInfo.InvariantCulture), connection.Token);
            if (++tick % 2 == 0)
                    foreach (var listener in pending.Listeners.Keys) listener.Writer.TryWrite(Share.Heartbeat);
            }
        }
    }
    catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
    finally
    {
        if (share is not null)
        {
            if (ended) RememberEnd(id);
            shares.TryRemove(id, out _);
            share.Finish(ended);
        }
        roomSlots.Release();
    }
});

app.MapMethods("/s/{id}/stream", ["GET", "CONNECT"], async (string id, HttpContext context) =>
{
    if (!context.WebSockets.IsWebSocketRequest || !shares.TryGetValue(id, out var share))
    {
        context.Response.StatusCode = 404;
        return;
    }
    if (shutdown.IsCancellationRequested || !share.Slots.Wait(0))
    {
        rejected.Add(1, new KeyValuePair<string, object?>("reason", "room-listener-capacity"));
        context.Response.StatusCode = 503;
        return;
    }
    if (!listenerSlots.Wait(0))
    {
        share.Slots.Release();
        rejected.Add(1, new KeyValuePair<string, object?>("reason", "server-listener-capacity"));
        context.Response.StatusCode = 503;
        return;
    }
    Channel<byte[]>? queue = null;
    try
    {
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var hello = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, shutdown);
        hello.CancelAfter(TimeSpan.FromSeconds(5));
        var proof = new byte[64];
        var message = await Read(socket, proof, hello.Token);
        bool valid = message is { Kind: WebSocketMessageType.Text, Count: 64 } &&
            share.Authorize(proof);
        CryptographicOperations.ZeroMemory(proof);
        if (!valid)
        {
            await Send(socket, "invalid", hello.Token);
            await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Invalid listening credentials", hello.Token);
            return;
        }
        if (context.Request.Query["audio"] != "opus")
        {
            await Send(socket, "opus-required", hello.Token);
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, hello.Token);
            return;
        }
        queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(24)
        {
            FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true
        }, itemDropped: packet => { if (!ReferenceEquals(packet, Share.Heartbeat)) dropped.Add(1); });
        if (!share.Add(queue)) return;
        await Send(socket, "ready-opus", hello.Token);
        using var receiveCancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, shutdown);
        var receive = socket.ReceiveAsync(new byte[1].AsMemory(), receiveCancellation.Token).AsTask();
        var send = StreamAudio(queue.Reader, socket, share, receiveCancellation.Token);
        await Task.WhenAny(send, receive);
        await receiveCancellation.CancelAsync();
        await Task.WhenAll(send, receive);
    }
    catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
    finally
    {
        if (queue is not null) share.Listeners.TryRemove(queue, out _);
        share.Slots.Release();
        listenerSlots.Release();
    }
});

app.Lifetime.ApplicationStarted.Register(() => log.LogInformation("Relay accepting connections."));
shutdown.Register(() => log.LogInformation("Relay draining connections."));
await app.RunAsync();
return 0;

void RememberEnd(string id) => endedShares.Set(id, true, new MemoryCacheEntryOptions
{
    Size = 1,
    AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5)
});

static int Limit(string name, int fallback, int maximum)
{
    var value = Environment.GetEnvironmentVariable(name);
    if (string.IsNullOrEmpty(value)) return fallback;
    if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int result) && result >= 1 && result <= maximum)
        return result;
    throw new InvalidOperationException($"{name} must be an integer from 1 through {maximum}.");
}

static async Task StreamAudio(ChannelReader<byte[]> queue, WebSocket socket, Share share, CancellationToken cancellationToken)
{
    using var sendLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    await foreach (var packet in queue.ReadAllAsync(cancellationToken))
    {
        if (share.Closed) break;
        sendLimit.CancelAfter(TimeSpan.FromSeconds(5));
        var type = ReferenceEquals(packet, Share.Heartbeat) ? WebSocketMessageType.Text : WebSocketMessageType.Binary;
        await socket.SendAsync(packet.AsMemory(), type, true, sendLimit.Token);
        sendLimit.CancelAfter(Timeout.InfiniteTimeSpan);
    }
    sendLimit.CancelAfter(TimeSpan.FromSeconds(2));
    if (share.Ended) await Send(socket, "ended", sendLimit.Token);
    await socket.CloseOutputAsync((WebSocketCloseStatus)(share.Ended ? 4001 : 1012), null, sendLimit.Token);
}

static async ValueTask<(WebSocketMessageType Kind, int Count)> Read(WebSocket socket, Memory<byte> buffer, CancellationToken token)
{
    int length = 0;
    while (length < buffer.Length)
    {
        var part = await socket.ReceiveAsync(buffer[length..], token);
        length += part.Count;
        if (part.EndOfMessage || part.MessageType == WebSocketMessageType.Close) return (part.MessageType, length);
    }
    return (WebSocketMessageType.Close, 0);
}

static ValueTask Send(WebSocket socket, string text, CancellationToken token) =>
    socket.SendAsync(Encoding.ASCII.GetBytes(text).AsMemory(), WebSocketMessageType.Text, true, token);

static bool IsSessionId(string value) => Regex.IsMatch(value, @"\A[a-f0-9]{32}\z");

static byte[] Asset(string name)
{
    using var stream = typeof(Share).Assembly.GetManifestResourceStream("Relay." + name)!;
    using var copy = new MemoryStream();
    stream.CopyTo(copy);
    return copy.ToArray();
}

sealed class Share(byte[] proof, int maxPerRoom)
{
    internal static readonly byte[] Heartbeat = "ping"u8.ToArray();
    internal readonly SemaphoreSlim Slots = new(maxPerRoom);
    internal readonly ConcurrentDictionary<Channel<byte[]>, byte> Listeners = new();
    private readonly object lifecycle = new();
    internal volatile bool Closed;
    internal volatile bool Ended;

    internal bool Authorize(ReadOnlySpan<byte> candidate)
    {
        lock (lifecycle) return !Closed && CryptographicOperations.FixedTimeEquals(candidate, proof);
    }

    internal bool Add(Channel<byte[]> queue)
    {
        lock (lifecycle) return !Closed && Listeners.TryAdd(queue, 0);
    }

    internal void Finish(bool ended)
    {
        lock (lifecycle)
        {
            Ended = ended;
            Closed = true;
            foreach (var listener in Listeners.Keys) listener.Writer.TryComplete();
            CryptographicOperations.ZeroMemory(proof);
        }
    }
}
