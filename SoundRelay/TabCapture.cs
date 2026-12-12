using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace SoundRelay;

internal sealed class TabCapture : IDisposable
{
    private const int BlockSize = 960 * 2 * sizeof(float);
    private readonly byte[] token = Encoding.ASCII.GetBytes(RandomNumberGenerator.GetHexString(64));
    private readonly WebApplication app;
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly AudioSamples publish;
    private readonly Action<string> interrupted;
    private readonly CancellationTokenSource ending = new();
    private Uri local = null!;
    private int claimed, disposed;

    private TabCapture(AudioSamples publish, Action<string> interrupted)
    {
        this.publish = publish;
        this.interrupted = interrupted;
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [], ContentRootPath = AppContext.BaseDirectory, EnvironmentName = "Production"
        });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Listen(IPAddress.Loopback, 0);
            server.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(8);
            server.Limits.MaxRequestBodySize = 0;
            server.Limits.MaxConcurrentUpgradedConnections = 4;
        });
        app = builder.Build();
        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(10),
            KeepAliveTimeout = TimeSpan.FromSeconds(15)
        });
        app.Use(async (context, next) =>
        {
            if (local is not { } address || context.Request.Host.Value != address.Authority)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            var headers = context.Response.Headers;
            headers.CacheControl = "no-store";
            headers["Referrer-Policy"] = "no-referrer";
            headers["X-Content-Type-Options"] = "nosniff";
            headers.ContentSecurityPolicy = $"default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; connect-src 'self' ws://{address.Authority}; frame-ancestors 'none'; base-uri 'none'";
            await next(context);
        });
        MapAsset("/", "TabHost.index.html", "text/html; charset=utf-8");
        MapAsset("/capture.js", "TabHost.capture.js", "text/javascript; charset=utf-8");
        MapAsset("/pcm.js", "TabHost.pcm.js", "text/javascript; charset=utf-8");
        MapAsset("/listener.css", "Listener.listener.css", "text/css; charset=utf-8");
        MapAsset("/icon.svg", "Listener.icon.svg", "image/svg+xml");
        app.MapGet("/capture", Receive);
    }

    internal static async Task<TabCapture> StartAsync(AudioSamples publish, Action<string> interrupted, Action<Uri> openBrowser,
        CancellationToken cancellationToken)
    {
        var capture = new TabCapture(publish, interrupted);
        try
        {
            await capture.app.StartAsync(cancellationToken);
            capture.local = new Uri(capture.app.Urls.Single());
            openBrowser(new UriBuilder(capture.local) { Fragment = Encoding.ASCII.GetString(capture.token) }.Uri);
            await capture.ready.Task.WaitAsync(TimeSpan.FromMinutes(2), cancellationToken);
            return capture;
        }
        catch (TimeoutException ex)
        {
            capture.Dispose();
            throw new InvalidOperationException("No browser tab was shared. Start again, choose a tab, and turn on tab audio.", ex);
        }
        catch
        {
            capture.Dispose();
            throw;
        }
    }

    internal static void OpenInBrowser(Uri address)
    {
        try { using var browser = Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException("Couldn’t open your default browser. Set Chrome or Edge as the default and try again.");
        }
    }

    private void MapAsset(string route, string asset, string mime)
    {
        byte[] content = InternetStream.ReadAsset(asset);
        app.MapGet(route, () => Results.Bytes(content, mime));
    }

    private async Task Receive(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest ||
            context.Request.Headers.Origin.ToString() != local.GetLeftPart(UriPartial.Authority) ||
            Volatile.Read(ref claimed) != 0)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ending.Token, context.RequestAborted);
        bool ownsCapture = false;
        try
        {
            using var auth = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            auth.CancelAfter(TimeSpan.FromSeconds(5));
            var supplied = new byte[token.Length];
            var hello = await socket.ReceiveAsync(supplied.AsMemory(), auth.Token);
            bool authenticated = hello is { MessageType: WebSocketMessageType.Text, EndOfMessage: true } &&
                hello.Count == supplied.Length && CryptographicOperations.FixedTimeEquals(token, supplied);
            CryptographicOperations.ZeroMemory(supplied);
            if (!authenticated || Interlocked.Exchange(ref claimed, 1) != 0)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Invalid capture session", auth.Token);
                return;
            }

            ownsCapture = true;
            await socket.SendAsync("ready"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, lifetime.Token);
            ready.TrySetResult();
            var block = new byte[BlockSize];
            int offset = 0;
            while (!lifetime.IsCancellationRequested)
            {
                var packet = await socket.ReceiveAsync(block.AsMemory(offset), lifetime.Token);
                if (packet.MessageType != WebSocketMessageType.Binary || packet.Count == 0) break;
                offset += packet.Count;
                if (packet.EndOfMessage)
                {
                    if (offset != block.Length) break;
                    publish(block);
                    offset = 0;
                }
                else if (offset == block.Length) break;
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally
        {
            // Stop is also notified when a browser process disappears or its capture track ends.
            if (ownsCapture && Volatile.Read(ref disposed) == 0)
            {
                ready.TrySetException(new InvalidOperationException("The browser stopped sharing that tab. Start a new share to choose a tab."));
                interrupted("The browser stopped sharing that tab. Start a new share to choose a tab.");
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        ending.Cancel();
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            app.StopAsync(limit.Token).GetAwaiter().GetResult();
        }
        finally
        {
            app.DisposeAsync().AsTask().GetAwaiter().GetResult();
            ending.Dispose();
            CryptographicOperations.ZeroMemory(token);
        }
    }
}
