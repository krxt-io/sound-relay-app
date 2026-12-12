using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length is < 1 or > 3) throw new ArgumentException("Usage: RelayLoad.cs -- <relay DLL> [rooms] [listeners per room]");
int rooms = args.Length >= 2 ? int.Parse(args[1]) : 32;
int seats = args.Length >= 3 ? int.Parse(args[2]) : 8;
if (rooms is < 1 or > 512 || seats is < 1 or > 4096 || rooms * seats > 8192)
    throw new ArgumentOutOfRangeException(nameof(args), "The requested capacity exceeds the relay settings range.");
const int frames = 3000, reconnectAt = 1500;
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var ct = deadline.Token;
var portFinder = new TcpListener(IPAddress.Loopback, 0);
portFinder.Start();
int port = ((IPEndPoint)portFinder.LocalEndpoint).Port;
portFinder.Stop();
var origin = new Uri($"ws://127.0.0.1:{port}");
string token = RandomNumberGenerator.GetHexString(64);
byte[] proof = Encoding.ASCII.GetBytes(RandomNumberGenerator.GetHexString(64));
var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
start.ArgumentList.Add(Path.GetFullPath(args[0]));
start.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}";
start.Environment.Remove("ASPNETCORE_HTTP_PORTS");
start.Environment.Remove("SOUND_RELAY_HOSTED_TOKEN_FILE");
start.Environment["SOUND_RELAY_HOSTED_TOKEN"] = token;
start.Environment["SOUND_RELAY_MAX_ROOMS"] = rooms.ToString();
start.Environment["SOUND_RELAY_MAX_LISTENERS_PER_ROOM"] = seats.ToString();
start.Environment["SOUND_RELAY_MAX_LISTENERS"] = (rooms * seats).ToString();
using var server = Process.Start(start) ?? throw new Exception("Relay did not start");
var publishers = new ClientWebSocket[rooms];
var listeners = new ClientWebSocket[rooms * seats];
try
{
    using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
    for (int attempt = 0; ; attempt++)
    {
        try
        {
            using var response = await http.GetAsync($"http://127.0.0.1:{port}/healthz", ct);
            Require(response.StatusCode == HttpStatusCode.NoContent, "Unexpected health response");
            break;
        }
        catch (HttpRequestException) when (attempt < 79 && !server.HasExited)
        {
            await Task.Delay(100, ct);
        }
    }
    await Task.WhenAll(Enumerable.Range(0, rooms).Select(async room =>
        publishers[room] = await Join(room, publisher: true)));
    using var joinSlots = new SemaphoreSlim(256);
    var joins = await Task.WhenAll(Enumerable.Range(0, listeners.Length).Select(async seat =>
    {
        await joinSlots.WaitAsync(ct);
        try
        {
            var timer = Stopwatch.StartNew();
            listeners[seat] = await Join(seat / seats);
            return timer.Elapsed.TotalMilliseconds;
        }
        finally { joinSlots.Release(); }
    }));
    await Reject(0, publisher: false);
    await Reject(rooms, publisher: true);
    Console.WriteLine($"PASS {rooms} rooms and {listeners.Length} listeners joined. Join p95 {P95(joins):F0} ms with up to 256 concurrent handshakes. Excess room and listener each returned HTTP 503.");

    // Synthetic packets exercise fan-out at the normal quality data rate. Browser tests cover decoding.
    var reconnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var reads = listeners.Select(async (socket, index) =>
    {
        var before = await ReadFrames(socket, index / seats, reconnectAt);
        Require(before.First == 0 && before.Count == reconnectAt, $"Listener {index} missed packets before reconnect");
        await reconnect.Task.WaitAsync(ct);
        socket.Abort();
        socket.Dispose();
        var timer = Stopwatch.StartNew();
        ClientWebSocket replacement;
        while (true)
        {
            try { replacement = await Join(index / seats); break; }
            catch (RelayFullException) when (timer.Elapsed < TimeSpan.FromSeconds(10)) { await Task.Delay(Random.Shared.Next(50, 201), ct); }
        }
        listeners[index] = replacement;
        var after = await ReadFrames(replacement, index / seats, frames);
        Require(after.First >= reconnectAt && after.Count == frames - after.First,
            $"Listener {index} missed packets after reconnect");
        return (Gap: after.First - reconnectAt, Packets: before.Count + after.Count, ResumeMs: after.FirstAt);
    }).ToArray();
    using var ticker = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
    var packets = Enumerable.Range(0, rooms).Select(_ => new byte[400]).ToArray();
    var cpuBefore = server.TotalProcessorTime;
    var audioTimer = Stopwatch.StartNew();
    long reconnectTime = 0;
    for (int frame = 0; frame < frames; frame++)
    {
        await ticker.WaitForNextTickAsync(ct);
        if (frame == reconnectAt)
        {
            reconnectTime = Stopwatch.GetTimestamp();
            reconnect.SetResult();
        }
        await Task.WhenAll(publishers.Select((publisher, room) =>
        {
            BinaryPrimitives.WriteInt32LittleEndian(packets[room], room);
            BinaryPrimitives.WriteInt32LittleEndian(packets[room].AsSpan(4), frame);
            return publisher.SendAsync(packets[room].AsMemory(), WebSocketMessageType.Binary, true, ct).AsTask();
        }));
    }
    var samples = await Task.WhenAll(reads);
    audioTimer.Stop();
    server.Refresh();
    var resumeMs = samples.Select(sample => Stopwatch.GetElapsedTime(reconnectTime, sample.ResumeMs).TotalMilliseconds).ToArray();
    int delivered = samples.Sum(sample => sample.Packets);
    double seconds = audioTimer.Elapsed.TotalSeconds;
    double logicalCores = (server.TotalProcessorTime - cpuBefore).TotalSeconds / seconds;
    double mib = server.PeakWorkingSet64 / (1024.0 * 1024);
    double payloadMbps = delivered * 400.0 * 8 / seconds / 1_000_000;
    Console.WriteLine($"PASS {delivered:N0} packets delivered over {seconds:F1} s. Audio resume p95 {P95(resumeMs):F0} ms, slowest {resumeMs.Max():F0} ms. Largest reconnect gap {samples.Max(sample => sample.Gap)} packets.");
    Console.WriteLine($"Relay process used {logicalCores:F2} logical cores on average and {mib:F0} MiB peak working set. Delivered {payloadMbps:F1} Mbps of payload.");

    await publishers[0].SendAsync("ended"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, ct);
    byte[] control = new byte[32];
    while (true)
    {
        var result = await publishers[0].ReceiveAsync(control.AsMemory(), ct);
        if (control.AsSpan(0, result.Count).SequenceEqual("stopped"u8)) break;
        Require(result.MessageType == WebSocketMessageType.Text, "Publisher closed without stop acknowledgement");
    }
    using var ended = await http.GetAsync($"http://127.0.0.1:{port}/s/{RoomId(0)}", ct);
    Require(ended.StatusCode == HttpStatusCode.NotFound, "Stopped room link remained visible");
    using var status = await http.GetAsync($"http://127.0.0.1:{port}/s/{RoomId(0)}/status", ct);
    Require(status.StatusCode == HttpStatusCode.Gone, "Stopped room did not expose its terminal status");
    using var replacementRoom = await Join(rooms, publisher: true);
    Console.WriteLine("PASS Stopping a room revoked its link and freed capacity for a new room.");
}
finally
{
    foreach (var socket in listeners.Concat(publishers)) socket?.Dispose();
    if (!server.HasExited)
    {
        server.Kill();
        await server.WaitForExitAsync();
    }
}

static string RoomId(int room) => (room + 1).ToString("x32");

ClientWebSocket NewSocket(bool publisher)
{
    var socket = new ClientWebSocket();
    socket.Options.CollectHttpResponseDetails = true;
    if (publisher) socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
    return socket;
}

Uri Endpoint(int room, bool publisher) => new(origin,
    $"/s/{RoomId(room)}/{(publisher ? "publish" : "stream?audio=opus")}");

async Task<ClientWebSocket> Join(int room, bool publisher = false)
{
    var socket = NewSocket(publisher);
    try
    {
        await socket.ConnectAsync(Endpoint(room, publisher), ct);
        await socket.SendAsync(proof.AsMemory(), WebSocketMessageType.Text, true, ct);
        byte[] response = new byte[16];
        var message = await socket.ReceiveAsync(response.AsMemory(), ct);
        Require(response.AsSpan(0, message.Count).SequenceEqual(publisher ? "ready"u8 : "ready-opus"u8), "Unexpected handshake");
        return socket;
    }
    catch (WebSocketException) when (socket.HttpStatusCode == HttpStatusCode.ServiceUnavailable)
    {
        socket.Dispose();
        throw new RelayFullException();
    }
    catch
    {
        socket.Dispose();
        throw;
    }
}

async Task Reject(int room, bool publisher)
{
    try { using var unexpected = await Join(room, publisher); }
    catch (RelayFullException) { return; }
    throw new Exception("Relay admitted a connection beyond its configured limit");
}

async Task<(int First, int Count, long FirstAt)> ReadFrames(ClientWebSocket socket, int room, int until)
{
    byte[] buffer = new byte[512];
    int first = -1, previous = -1, count = 0;
    long firstAt = 0;
    while (previous < until - 1)
    {
        var message = await socket.ReceiveAsync(buffer.AsMemory(), ct);
        if (message.MessageType == WebSocketMessageType.Text) continue;
        Require(message.MessageType == WebSocketMessageType.Binary && message.EndOfMessage && message.Count == 400,
            "Listener received an incomplete frame or disconnected");
        Require(BinaryPrimitives.ReadInt32LittleEndian(buffer) == room, "Audio crossed room boundaries");
        int frame = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(4));
        if (first < 0)
        {
            first = frame;
            firstAt = Stopwatch.GetTimestamp();
        }
        else Require(frame == previous + 1, "Listener dropped or reordered a frame during steady playback");
        previous = frame;
        count++;
    }
    return (first, count, firstAt);
}

static double P95(double[] samples) => samples.Order().ElementAt((int)Math.Ceiling(samples.Length * .95) - 1);

static void Require(bool condition, string error)
{
    if (!condition) throw new InvalidOperationException(error);
}

sealed class RelayFullException : Exception;
