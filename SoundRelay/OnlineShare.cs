using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SoundRelay;

internal sealed class PublicTunnel : IDisposable
{
    private readonly Process process;
    private int stopped, published;

    internal Uri Address { get; private set; } = null!;

    private PublicTunnel(Process process) => this.process = process;

    internal static async Task<PublicTunnel> OpenAsync(Uri local, Action<string> interrupted, CancellationToken cancellationToken)
    {
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        opening.CancelAfter(TimeSpan.FromSeconds(65));
        try
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                var tunnel = await OpenConnection(local, interrupted, opening.Token);
                try
                {
                    if (await WaitForPublicAddress(tunnel.Address, tunnel.process, opening.Token))
                    {
                        Volatile.Write(ref tunnel.published, 1);
                        if (!tunnel.process.HasExited) return tunnel;
                    }
                }
                catch
                {
                    tunnel.Dispose();
                    throw;
                }
                tunnel.Dispose();
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("The internet link took too long to start. Try again in a moment.", ex);
        }
        throw new InvalidOperationException("Cloudflare opened a connection but couldn’t publish a listening address. Try again in a moment.");
    }

    private static async Task<PublicTunnel> OpenConnection(Uri local, Action<string> interrupted, CancellationToken cancellationToken)
    {
        string executable = Environment.GetEnvironmentVariable("SOUND_RELAY_TUNNEL_EXE")
            ?? Path.Combine(AppContext.BaseDirectory, "cloudflared.exe");
        if (!File.Exists(executable))
            throw new InvalidOperationException("The connection helper is missing. Open Sound Relay from its complete Windows download.");

        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(executable))!
        };
        foreach (var argument in new[] { "tunnel", "--no-autoupdate", "--protocol", "http2", "--url", local.ToString() })
            start.ArgumentList.Add(argument);

        var process = new Process { StartInfo = start };
        var tunnel = new PublicTunnel(process);
        var address = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void ReadLine(object sender, DataReceivedEventArgs e)
        {
            if (e.Data is null) return;
            var match = Regex.Match(e.Data, @"https://[a-z0-9-]+\.trycloudflare\.com\b");
            if (match.Success) address.TrySetResult(new Uri(match.Value));
            if (e.Data.Contains("Registered tunnel connection", StringComparison.Ordinal)) registered.TrySetResult();
        }
        process.ErrorDataReceived += ReadLine;
        process.OutputDataReceived += ReadLine;
        process.Exited += (_, _) =>
        {
            exited.TrySetResult();
            if (Volatile.Read(ref tunnel.published) != 0 && Volatile.Read(ref tunnel.stopped) == 0)
                interrupted("The internet connection ended. Start a new share to get a fresh link.");
        };
        process.EnableRaisingEvents = true;

        try
        {
            if (!process.Start()) throw new InvalidOperationException("Couldn’t open the internet connection helper.");
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();
            var ready = Task.WhenAll(address.Task, registered.Task);
            var completed = await Task.WhenAny(ready, exited.Task).WaitAsync(TimeSpan.FromSeconds(35), cancellationToken);
            if (completed != ready || process.HasExited)
                throw new InvalidOperationException("Couldn’t connect to Cloudflare. Check your internet connection and try again.");
            tunnel.Address = await address.Task;
            return tunnel;
        }
        catch (TimeoutException ex)
        {
            tunnel.Dispose();
            throw new InvalidOperationException("The internet link took too long to start. Try again in a moment.", ex);
        }
        catch
        {
            tunnel.Dispose();
            throw;
        }
    }

    private static async Task<bool> WaitForPublicAddress(Uri address, Process process, CancellationToken cancellationToken)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        var stopwatch = Stopwatch.StartNew();
        string query = $"https://cloudflare-dns.com/dns-query?name={address.DnsSafeHost}&type=A";
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(15) && !process.HasExited)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attempt.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                if ((await Dns.GetHostAddressesAsync(address.DnsSafeHost, attempt.Token)).Length > 0) return true;
            }
            catch (SocketException) { }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }

            // The user's resolver can still cache a negative result while the public DNS record is published.
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, query);
                request.Headers.Accept.ParseAdd("application/dns-json");
                using var response = await http.SendAsync(request, cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    using var payload = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken),
                        cancellationToken: cancellationToken);
                    if (payload.RootElement.TryGetProperty("Answer", out var answers) && answers.ValueKind == JsonValueKind.Array &&
                        answers.EnumerateArray().Any(answer => answer.TryGetProperty("data", out var data) &&
                            data.ValueKind == JsonValueKind.String && IPAddress.TryParse(data.GetString(), out _))) return true;
                }
            }
            catch (HttpRequestException) { }
            catch (JsonException) { }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            await Task.Delay(950, cancellationToken);
        }
        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0) return;
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(2500);
            }
        }
        catch (InvalidOperationException) { }
        finally { process.Dispose(); }
    }
}

internal sealed class OnlineShare : IDisposable
{
    private readonly InternetStream stream;
    private readonly PublicTunnel tunnel;
    private readonly IDisposable capture;
    private int disposed;

    private OnlineShare(InternetStream stream, PublicTunnel tunnel, IDisposable capture)
    {
        this.stream = stream;
        this.tunnel = tunnel;
        this.capture = capture;
        Link = stream.Invite(tunnel.Address);
    }

    internal Uri Link { get; }
    internal int ListenerCount => stream.ListenerCount;

    internal static async Task<OnlineShare> StartAsync(IAudioSystem audio, AudioDevice source, Action<string> interrupted,
        CancellationToken cancellationToken)
    {
        var stream = await InternetStream.StartAsync(cancellationToken);
        PublicTunnel? tunnel = null;
        try
        {
            tunnel = await PublicTunnel.OpenAsync(stream.LocalAddress, interrupted, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var capture = audio.Capture(source, stream.Publish, interrupted);
            return new OnlineShare(stream, tunnel, capture);
        }
        catch
        {
            try { tunnel?.Dispose(); }
            finally { await stream.DisposeAsync(); }
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { capture.Dispose(); }
        finally
        {
            try { stream.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            finally { tunnel.Dispose(); }
        }
    }
}
