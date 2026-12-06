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
    private readonly object publication = new();
    private int stopped;
    private bool published;

    internal Uri Address { get; private set; } = null!;

    private PublicTunnel(Process process) => this.process = process;

    internal static async Task<PublicTunnel> OpenAsync(Uri local, string readinessId, Action<string> interrupted,
        CancellationToken cancellationToken)
    {
        string executable = Environment.GetEnvironmentVariable("SOUND_RELAY_TUNNEL_EXE")
            ?? Path.Combine(AppContext.BaseDirectory, "cloudflared.exe");
        if (!File.Exists(executable))
            throw new InvalidOperationException("The connection helper is missing. Open Sound Relay from its complete Windows download.");

        foreach (string protocol in new[] { "auto", "http2", "auto" })
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attempt.CancelAfter(TimeSpan.FromSeconds(30));
            PublicTunnel? tunnel = null;
            bool keep = false;
            try
            {
                tunnel = await OpenConnection(executable, protocol, local, interrupted, attempt.Token);
                if (tunnel is null || !await WaitForPublicAddress(tunnel.Address, readinessId, tunnel.process, attempt.Token)) continue;

                lock (tunnel.publication)
                    keep = tunnel.published = !tunnel.process.HasExited;
                if (keep) return tunnel;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            finally
            {
                if (!keep) tunnel?.Dispose();
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        throw new InvalidOperationException("Couldn’t reach Cloudflare’s listening page. Check your internet connection and try starting the share again.");
    }

    private static async Task<PublicTunnel?> OpenConnection(string executable, string protocol, Uri local,
        Action<string> interrupted, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(executable))!
        };
        foreach (var argument in new[] { "tunnel", "--no-autoupdate", "--protocol", protocol, "--url", local.ToString() })
            start.ArgumentList.Add(argument);

        var process = new Process { StartInfo = start };
        var tunnel = new PublicTunnel(process);
        var address = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void ReadLine(object sender, DataReceivedEventArgs e)
        {
            if (e.Data is null) return;
            var match = Regex.Match(e.Data, @"https://[a-z0-9-]+\.trycloudflare\.com(?![a-z0-9.-])");
            if (match.Success) address.TrySetResult(new Uri(match.Value));
            if (e.Data.Contains("Registered tunnel connection", StringComparison.Ordinal)) registered.TrySetResult();
        }
        process.ErrorDataReceived += ReadLine;
        process.OutputDataReceived += ReadLine;
        process.Exited += (_, _) =>
        {
            exited.TrySetResult();
            lock (tunnel.publication)
                if (!tunnel.published || Volatile.Read(ref tunnel.stopped) != 0) return;
            interrupted("The internet connection ended. Start a new share to get a fresh link.");
        };
        process.EnableRaisingEvents = true;

        try
        {
            if (!process.Start()) throw new InvalidOperationException("Couldn’t open the internet connection helper.");
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();
            var ready = Task.WhenAll(address.Task, registered.Task);
            var completed = await Task.WhenAny(ready, exited.Task).WaitAsync(cancellationToken);
            if (completed != ready || process.HasExited)
            {
                tunnel.Dispose();
                return null;
            }
            tunnel.Address = await address.Task;
            return tunnel;
        }
        catch
        {
            tunnel.Dispose();
            throw;
        }
    }

    private static async Task<bool> WaitForPublicAddress(Uri address, string readinessId, Process process, CancellationToken cancellationToken)
    {
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(3) };
        IPAddress[] addresses = [];
        using var publicDns = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectCallback = async (context, token) =>
            {
                // Only the destination IP changes. HttpClient still validates TLS for the public hostname.
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        }) { Timeout = TimeSpan.FromSeconds(3) };
        string query = $"https://1.1.1.1/dns-query?name={address.DnsSafeHost}&type=A";
        while (!process.HasExited)
        {
            if (await ProbeAsync(address, readinessId, http, cancellationToken)) return true;

            if (addresses.Length == 0)
            {
                // The local resolver can cache a negative result while the public record is being published.
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, query);
                    request.Headers.Accept.ParseAdd("application/dns-json");
                    using var response = await http.SendAsync(request, cancellationToken);
                    if (response.IsSuccessStatusCode)
                    {
                        using var payload = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
                        if (payload.RootElement.ValueKind == JsonValueKind.Object &&
                            payload.RootElement.TryGetProperty("Answer", out var answers) && answers.ValueKind == JsonValueKind.Array)
                            addresses = answers.EnumerateArray()
                                .Select(answer => answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("data", out var data) &&
                                    data.ValueKind == JsonValueKind.String && IPAddress.TryParse(data.GetString(), out var ip) ? ip : null)
                                .OfType<IPAddress>().Where(ip => ip.AddressFamily == AddressFamily.InterNetwork).ToArray();
                    }
                }
                catch (HttpRequestException) { }
                catch (JsonException) { }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            }
            if (addresses.Length > 0 && await ProbeAsync(address, readinessId, publicDns, cancellationToken)) return true;
            await Task.Delay(750, cancellationToken);
        }
        return false;
    }

    private static async Task<bool> ProbeAsync(Uri address, string readinessId, HttpClient http, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            return response.StatusCode == HttpStatusCode.OK && response.Headers.TryGetValues("X-Sound-Relay-Ready", out var values) &&
                values.Contains(readinessId, StringComparer.Ordinal);
        }
        catch (HttpRequestException) { }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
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
            tunnel = await PublicTunnel.OpenAsync(stream.LocalAddress, stream.ReadinessId, interrupted, cancellationToken);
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
