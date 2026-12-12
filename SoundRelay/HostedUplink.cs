using System.Net.WebSockets;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace SoundRelay;

internal sealed class HostedUplink : IDisposable
{
    private readonly Channel<byte[]> queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(24)
    {
        FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true
    });
    private readonly CancellationTokenSource stopping = new();
    private readonly CancellationTokenSource aborting = new();
    private readonly Uri publisher;
    private readonly string token;
    private readonly string proof;
    private readonly RemoteCertificateValidationCallback? certificateValidation;
    private Task run = Task.CompletedTask;
    private int listeners;
    private bool disposed;

    internal Uri Address { get; }
    internal int ListenerCount => Volatile.Read(ref listeners);

    private HostedUplink(Uri root, string token, string proof, RemoteCertificateValidationCallback? certificateValidation)
    {
        this.token = token;
        this.proof = proof;
        this.certificateValidation = certificateValidation;
        Address = new Uri(root, "/s/" + RandomNumberGenerator.GetHexString(32).ToLowerInvariant());
        publisher = new UriBuilder(Address) { Scheme = "wss", Path = Address.AbsolutePath + "/publish" }.Uri;
    }

    internal static async Task<HostedUplink> OpenAsync(Uri root, string proof, Action<string> interrupted,
        CancellationToken cancellationToken, RemoteCertificateValidationCallback? certificateValidation = null)
    {
        string? token = Environment.GetEnvironmentVariable("SOUND_RELAY_HOSTED_TOKEN");
        if (token is null || token.Length != 64 || !token.All(Uri.IsHexDigit))
            throw new InvalidOperationException("Set a 64-character hexadecimal publishing token for the hosted relay.");

        var uplink = new HostedUplink(root, token, proof, certificateValidation);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(8));
            var socket = await uplink.Connect(limit.Token);
            uplink.run = Task.Run(() => uplink.Run(socket, interrupted));
            return uplink;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is WebSocketException or OperationCanceledException)
        {
            uplink.Dispose();
            throw new InvalidOperationException("Couldn’t start the hosted relay. Check its address, publishing token, and TLS configuration.", ex);
        }
        catch
        {
            uplink.Dispose();
            throw;
        }
    }

    internal void Publish(byte[] packet) => queue.Writer.TryWrite(packet);

    private async Task<ClientWebSocket> Connect(CancellationToken token)
    {
        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(5);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(5);
        socket.Options.RemoteCertificateValidationCallback = certificateValidation;
        socket.Options.SetRequestHeader("Authorization", "Bearer " + this.token);
        try
        {
            await socket.ConnectAsync(publisher, token);
            await socket.SendAsync(Encoding.ASCII.GetBytes(proof).AsMemory(), WebSocketMessageType.Text, true, token);
            var response = new byte[12];
            var received = await socket.ReceiveAsync(response.AsMemory(), token);
            if (received.MessageType != WebSocketMessageType.Text || !received.EndOfMessage ||
                !response.AsSpan(0, received.Count).SequenceEqual("ready"u8))
                throw new WebSocketException("The hosted relay did not register this share.");
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }

    private async Task Run(ClientWebSocket socket, Action<string> interrupted)
    {
        while (true)
        {
            using (socket)
            using (var connection = CancellationTokenSource.CreateLinkedTokenSource(aborting.Token))
            {
                var send = Send(socket, connection.Token);
                var receive = Receive(socket, connection.Token);
                if (await Task.WhenAny(send, receive) == send && stopping.IsCancellationRequested && send.IsCompletedSuccessfully)
                {
                    try { await receive.WaitAsync(connection.Token); }
                    catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
                }
                await connection.CancelAsync();
                try { await Task.WhenAll(send, receive); }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
            }
            Volatile.Write(ref listeners, 0);
            if (stopping.IsCancellationRequested) return;

            ClientWebSocket? replacement = null;
            using var reconnect = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
            reconnect.CancelAfter(TimeSpan.FromSeconds(45));
            while (!reconnect.IsCancellationRequested)
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(reconnect.Token);
                attempt.CancelAfter(TimeSpan.FromSeconds(6));
                try
                {
                    await Task.Delay(Random.Shared.Next(300, 901), attempt.Token);
                    replacement = await Connect(attempt.Token);
                    break;
                }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
            }
            if (replacement is null)
            {
                if (!stopping.IsCancellationRequested) interrupted("The hosted relay connection ended. Start a new share to try again.");
                return;
            }
            while (queue.Reader.TryRead(out _)) { }
            socket = replacement;
        }
    }

    private async Task Send(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        await foreach (var packet in queue.Reader.ReadAllAsync(cancellationToken))
        {
            if (stopping.IsCancellationRequested) break;
            await socket.SendAsync(packet.AsMemory(), WebSocketMessageType.Binary, true, cancellationToken);
        }
        if (socket.State == WebSocketState.Open)
            await socket.SendAsync("ended"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, cancellationToken);
    }

    private async Task Receive(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[16];
        while (!cancellationToken.IsCancellationRequested)
        {
            var message = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken);
            if (message is { MessageType: WebSocketMessageType.Text, EndOfMessage: true } &&
                buffer.AsSpan(0, message.Count).SequenceEqual("stopped"u8)) return;
            if (message.MessageType != WebSocketMessageType.Text || !message.EndOfMessage ||
                !System.Buffers.Text.Utf8Parser.TryParse(buffer.AsSpan(0, message.Count), out int count, out int consumed) ||
                consumed != message.Count || count is < 0 or > 4096) return;
            Volatile.Write(ref listeners, count);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        stopping.Cancel();
        aborting.CancelAfter(TimeSpan.FromSeconds(2));
        queue.Writer.TryComplete();
        try { run.GetAwaiter().GetResult(); }
        finally { stopping.Dispose(); aborting.Dispose(); }
    }
}
