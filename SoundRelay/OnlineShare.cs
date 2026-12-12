using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SoundRelay;

internal sealed class PublicTunnel : IDisposable
{
    // Published ED25519 host key, verified against localhost.run's DNSSEC-signed SSHFP record.
    private const string BackupHostKey = "localhost.run ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAILVqOuSMnyeGDVO1lG6EaG5In/dXABCchhmHKkuRU2s9";
    private static long cloudflareRetryAfter;
    private readonly Process? process;
    private readonly object publication = new();
    private int stopped;
    private bool published;

    internal Uri Address { get; private set; } = null!;
    internal bool UsesBackup => Address.Host.EndsWith(".app.lhr.life", StringComparison.Ordinal);

    private PublicTunnel(Process? process) => this.process = process;

    internal static Uri? ConfiguredHttpsAddress(string variable)
        => ValidateHttpsAddress(Environment.GetEnvironmentVariable(variable), variable);

    internal static Uri? ValidateHttpsAddress(string? value, string variable)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (Uri.TryCreate(value, UriKind.Absolute, out var address) && address.Scheme == Uri.UriSchemeHttps &&
            address.AbsolutePath == "/" && address.UserInfo.Length == 0 &&
            address.Query.Length == 0 && address.Fragment.Length == 0) return address;
        throw new InvalidOperationException($"{variable} must be an HTTPS address with no path, credentials, or query.");
    }

    internal static async Task<PublicTunnel> OpenAsync(Uri local, string readinessId, Action<string> interrupted,
        CancellationToken cancellationToken)
    {
        if (ConfiguredHttpsAddress("SOUND_RELAY_PUBLIC_URL") is { } stableAddress)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                if (await WaitForPublicAddress(stableAddress, readinessId, null, limit.Token))
                    return new PublicTunnel(null) { Address = stableAddress };
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            throw new InvalidOperationException("Couldn’t reach this share at your configured public address. Check that the tunnel is running and points to Sound Relay.");
        }

        string provider = Environment.GetEnvironmentVariable("SOUND_RELAY_PROVIDER") ?? "auto";
        if (provider is not ("auto" or "cloudflare" or "backup"))
            throw new InvalidOperationException("Set SOUND_RELAY_PROVIDER to auto, cloudflare, or backup.");
        bool windows = OperatingSystem.IsWindows();
        string? executable = Environment.GetEnvironmentVariable("SOUND_RELAY_TUNNEL_EXE")
            ?? (windows ? Path.Combine(AppContext.BaseDirectory, "cloudflared.exe")
                : FindExecutable(Path.Combine(AppContext.BaseDirectory, "cloudflared")) ?? FindExecutable("cloudflared"));
        if (executable is not null && !File.Exists(executable)) executable = null;
        string? ssh = windows
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH", "ssh.exe")
            : FindExecutable("ssh");
        if (ssh is not null && !File.Exists(ssh)) ssh = null;
        if (provider != "backup" && executable is null && (windows || provider == "cloudflare" || ssh is null))
            throw new InvalidOperationException(windows
                ? "The connection helper is missing. Open Sound Relay from its complete Windows download."
                : "Install cloudflared to create an online link, or configure a hosted relay.");
        if (!windows && provider == "backup" && ssh is null)
            throw new InvalidOperationException("Install the OpenSSH client to use the backup connection.");

        bool rateLimited = Environment.TickCount64 < Volatile.Read(ref cloudflareRetryAfter);
        if (provider != "backup" && !rateLimited && executable is not null)
        {
            var primary = StartInfo(executable);
            AddArguments(primary, ["tunnel", "--no-autoupdate", "--protocol", "auto", "--url", local.ToString()]);
            var tunnel = await TryOpen(primary, backup: false, timeoutSeconds: 22);
            if (tunnel is not null) return tunnel;
            if (!rateLimited) ConnectionDiagnostics.Log.ProviderUnavailable("cloudflare", "unreachable");
        }

        if (provider != "cloudflare" && ssh is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string keys = Path.GetTempFileName();
            try
            {
                await File.WriteAllTextAsync(keys, BackupHostKey + "\n", cancellationToken);
                var backup = StartInfo(ssh);
                AddArguments(backup, [
                    "-F", windows ? "NUL" : "/dev/null", "-T",
                    "-o", "StrictHostKeyChecking=yes", "-o", $"UserKnownHostsFile=\"{keys.Replace('\\', '/')}\"",
                    "-o", "GlobalKnownHostsFile=none", "-o", "HostKeyAlgorithms=ssh-ed25519", "-o", "UpdateHostKeys=no",
                    "-o", "IdentityFile=none", "-o", "IdentityAgent=none", "-o", "BatchMode=yes",
                    "-o", "ExitOnForwardFailure=yes", "-o", "ConnectTimeout=8", "-o", "ServerAliveInterval=15",
                    "-o", "ServerAliveCountMax=3", "-R", $"80:127.0.0.1:{local.Port}", "nokey@localhost.run", "--", "--output", "json"
                ]);
                var tunnel = await TryOpen(backup, backup: true, timeoutSeconds: 18);
                if (tunnel is not null) return tunnel;
                ConnectionDiagnostics.Log.ProviderUnavailable("backup", "unreachable");
            }
            finally
            {
                try { File.Delete(keys); }
                catch (IOException ex) { Trace.TraceWarning(ex.Message); }
                catch (UnauthorizedAccessException ex) { Trace.TraceWarning(ex.Message); }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new InvalidOperationException(rateLimited
            ? "Cloudflare is temporarily limiting new links. Wait a few minutes and try again."
            : "Couldn’t open an internet listening link. Check your connection and try starting the share again.");

        async Task<PublicTunnel?> TryOpen(ProcessStartInfo start, bool backup, int timeoutSeconds)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attempt.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            PublicTunnel? tunnel = null;
            bool keep = false;
            try
            {
                tunnel = await OpenConnection(start, backup, interrupted, attempt.Token);
                if (tunnel is null || !await WaitForPublicAddress(tunnel.Address, readinessId, tunnel.process!, attempt.Token))
                    return null;
                lock (tunnel.publication)
                    keep = tunnel.published = !attempt.IsCancellationRequested && !tunnel.process!.HasExited;
                return keep ? tunnel : null;
            }
            catch (CloudflareRateLimit)
            {
                ConnectionDiagnostics.Log.ProviderUnavailable("cloudflare", "rate-limited");
                Volatile.Write(ref cloudflareRetryAfter, Environment.TickCount64 + 120_000);
                rateLimited = true;
                return null;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
            catch (System.ComponentModel.Win32Exception ex) when (backup)
            {
                Trace.TraceWarning(ex.Message);
                return null;
            }
            finally
            {
                if (!keep) tunnel?.Dispose();
            }
        }
    }

    internal static string? FindExecutable(string name)
    {
        if (Path.IsPathRooted(name)) return File.Exists(name) ? name : null;
        foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (!Path.IsPathFullyQualified(directory)) continue;
            string path = Path.Combine(directory, name);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    private static ProcessStartInfo StartInfo(string executable) => new(executable)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardError = true,
        RedirectStandardOutput = true,
        WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(executable))!
    };

    private static void AddArguments(ProcessStartInfo start, string[] arguments)
    {
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
    }

    private static async Task<PublicTunnel?> OpenConnection(ProcessStartInfo start, bool backup,
        Action<string> interrupted, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var process = new Process { StartInfo = start };
        var tunnel = new PublicTunnel(process);
        var address = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var limited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void ReadLine(object sender, DataReceivedEventArgs e)
        {
            if (e.Data is null) return;
            if (backup)
            {
                if (ReadBackupAddress(e.Data) is Uri assigned)
                {
                    address.TrySetResult(assigned);
                    registered.TrySetResult();
                }
                return;
            }
            if (IsRateLimit(e.Data))
                limited.TrySetResult();
            var match = Regex.Match(e.Data, @"https://[a-z0-9-]+\.trycloudflare\.com(?![a-z0-9.-])");
            if (match.Success) address.TrySetResult(new Uri(match.Value));
            if (e.Data.Contains("Registered tunnel connection", StringComparison.Ordinal)) registered.TrySetResult();
        }
        process.ErrorDataReceived += ReadLine;
        process.OutputDataReceived += ReadLine;
        process.Exited += (_, _) =>
        {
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
            var exited = process.WaitForExitAsync(cancellationToken);
            var completed = await Task.WhenAny(ready, exited, limited.Task).WaitAsync(cancellationToken);
            if (limited.Task.IsCompleted) throw new CloudflareRateLimit();
            cancellationToken.ThrowIfCancellationRequested();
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

    internal static bool IsRateLimit(string line) =>
        Regex.IsMatch(line, @"quick tunnel provisioning failed with status 429(?![0-9])", RegexOptions.IgnoreCase);

    internal static Uri? ReadBackupAddress(string line)
    {
        if (!line.StartsWith('{')) return null;
        try
        {
            using var message = JsonDocument.Parse(line);
            var root = message.RootElement;
            if (!root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
                type.GetString() != "run.localhost.tunnel.registered" || !root.TryGetProperty("subject", out var subject) ||
                subject.ValueKind != JsonValueKind.String) return null;
            var host = subject.GetString();
            return host is not null && Regex.IsMatch(host, @"\A[a-z0-9-]+\.app\.lhr\.life\z")
                ? new UriBuilder("https", host).Uri : null;
        }
        catch (JsonException) { return null; }
    }

    private sealed class CloudflareRateLimit : Exception;

    private static async Task<bool> WaitForPublicAddress(Uri address, string readinessId, Process? process, CancellationToken cancellationToken)
    {
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(3) };
        if (process is null)
        {
            while (!await ProbeAsync(address, readinessId, http, cancellationToken))
                await Task.Delay(500, cancellationToken);
            return true;
        }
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
            using var round = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var systemProbe = ProbeAsync(address, readinessId, http, round.Token);
            var fallbackProbe = ProbeWithPublicDns(round.Token);
            var first = await Task.WhenAny(systemProbe, fallbackProbe);
            bool ready = await first;
            if (ready) await round.CancelAsync();
            try { ready |= await (first == systemProbe ? fallbackProbe : systemProbe); }
            catch (OperationCanceledException) when (ready && !cancellationToken.IsCancellationRequested) { }
            if (ready) return true;
            await Task.Delay(500, cancellationToken);
        }
        return false;

        async Task<bool> ProbeWithPublicDns(CancellationToken token)
        {
            if (addresses.Length == 0)
            {
                // The local resolver can cache a negative result while the public record is being published.
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, query);
                    request.Headers.Accept.ParseAdd("application/dns-json");
                    using var response = await http.SendAsync(request, token);
                    if (response.IsSuccessStatusCode)
                    {
                        using var payload = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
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
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            }
            return addresses.Length > 0 && await ProbeAsync(address, readinessId, publicDns, token);
        }
    }

    private static async Task<bool> ProbeAsync(Uri address, string readinessId, HttpClient http, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.GetAsync(new Uri(address, $"/s/{readinessId}"),
                HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            return response.StatusCode == HttpStatusCode.OK && response.Headers.TryGetValues("X-Sound-Relay-Ready", out var values) &&
                values.Contains(readinessId, StringComparer.Ordinal);
        }
        catch (HttpRequestException) { }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0 || process is null) return;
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
    private readonly IDisposable connection;
    private readonly HostedUplink? hosted;
    private readonly IDisposable capture;
    private int disposed;

    private OnlineShare(InternetStream stream, PublicTunnel? tunnel, HostedUplink? hosted, IDisposable capture)
    {
        this.stream = stream;
        this.hosted = hosted;
        connection = (IDisposable?)hosted ?? tunnel!;
        this.capture = capture;
        UsesBackup = tunnel?.UsesBackup == true;
        Link = stream.Invite(hosted?.Address ?? new Uri(tunnel!.Address, $"/s/{stream.ReadinessId}"));
    }

    internal Uri Link { get; }
    internal int ListenerCount => hosted?.ListenerCount ?? stream.ListenerCount;
    internal bool UsesBrowserTab => capture is TabCapture;
    internal bool UsesBackup { get; }

    internal static Task<OnlineShare> StartAsync(IAudioSystem audio, AudioDevice? source, string password, AudioQuality quality,
        Action<string> interrupted, Action<Uri> openTab, Action tabSelected, CancellationToken cancellationToken,
        RemoteCertificateValidationCallback? certificateValidation = null) =>
        StartAsync(source is null ? null : (samples, ended) => audio.Capture(source, samples, ended),
            password, quality, interrupted, openTab, tabSelected, cancellationToken, certificateValidation);

    private static async Task<OnlineShare> StartAsync(Func<AudioSamples, Action<string>, IDisposable>? captureDevice,
        string password, AudioQuality quality, Action<string> interrupted, Action<Uri> openTab, Action tabSelected,
        CancellationToken cancellationToken, RemoteCertificateValidationCallback? certificateValidation = null)
    {
        var elapsed = Stopwatch.StartNew();
        bool stable = PublicTunnel.ConfiguredHttpsAddress("SOUND_RELAY_PUBLIC_URL") is not null;
        var hostedAddresses = HostedAddresses();
        if (stable && hostedAddresses.Length > 0) throw new InvalidOperationException("Choose either a stable tunnel or a hosted relay.");
        var stream = await InternetStream.StartAsync(password, cancellationToken, stable ? 43879 : 0);
        stream.ConfigureQuality(quality, backup: false);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        PublicTunnel? tunnel = null;
        HostedUplink? hosted = null;
        IDisposable? capture = null;
        var openingTunnel = OpenConnection();
        Task<TabCapture>? openingTab = captureDevice is null ? StartTab() : null;
        try
        {
            if (openingTab is not null)
            {
                // The browser chooser and the internet setup can both run before the invite is displayed.
                await await Task.WhenAny((Task)openingTunnel, openingTab);
                capture = await openingTab;
            }
            (tunnel, hosted) = await openingTunnel;
            cancellationToken.ThrowIfCancellationRequested();
            if (tunnel?.UsesBackup == true)
            {
                stream.UseCompactAudio();
                stream.ConfigureQuality(quality, backup: true);
            }
            if (hosted is not null) stream.AttachRelay(hosted.Publish);
            capture ??= captureDevice!(stream.Publish, interrupted);
            ConnectionDiagnostics.Log.Link((int)elapsed.ElapsedMilliseconds, hosted is not null ? "hosted" :
                stable ? "stable" : tunnel?.UsesBackup == true ? "backup" : "quick");
            return new OnlineShare(stream, tunnel, hosted, capture);
        }
        catch
        {
            await startup.CancelAsync();
            try { (tunnel, hosted) = await openingTunnel; }
            catch (Exception ex) { Trace.TraceWarning(ex.Message); }
            if (openingTab is not null)
            {
                try { capture ??= await openingTab; }
                catch (Exception ex) { Trace.TraceWarning(ex.Message); }
            }
            try { capture?.Dispose(); }
            finally
            {
                try { ((IDisposable?)hosted ?? tunnel)?.Dispose(); }
                finally { await stream.DisposeAsync(); }
            }
            throw;
        }

        async Task<(PublicTunnel?, HostedUplink?)> OpenConnection()
        {
            if (hostedAddresses.Length == 0)
                return (await PublicTunnel.OpenAsync(stream.LocalAddress, stream.ReadinessId, interrupted, startup.Token), null);
            for (int i = 0; ; i++)
            {
                try { return (null, await HostedUplink.OpenAsync(hostedAddresses[i], stream.RelayProof, interrupted, startup.Token,
                    certificateValidation)); }
                catch (InvalidOperationException ex) when (ex.InnerException is System.Net.WebSockets.WebSocketException or
                    OperationCanceledException && i + 1 < hostedAddresses.Length && !startup.IsCancellationRequested) { }
            }
        }

        async Task<TabCapture> StartTab()
        {
            var tab = await TabCapture.StartAsync(stream.Publish, interrupted, openTab, startup.Token);
            tabSelected();
            return tab;
        }
    }

    private static Uri[] HostedAddresses()
    {
        string? pool = Environment.GetEnvironmentVariable("SOUND_RELAY_HOSTED_URLS");
        var direct = PublicTunnel.ConfiguredHttpsAddress("SOUND_RELAY_HOSTED_URL");
        if (string.IsNullOrWhiteSpace(pool)) return direct is null ? [] : [direct];
        if (direct is not null)
            throw new InvalidOperationException("Configure either a single hosted relay or a relay pool.");
        var addresses = pool.Split(',', StringSplitOptions.TrimEntries).Select(address =>
            PublicTunnel.ValidateHttpsAddress(address, "SOUND_RELAY_HOSTED_URLS") ??
                throw new InvalidOperationException("The hosted relay pool contains an empty address.")).Distinct().ToArray();
        Random.Shared.Shuffle(addresses);
        return addresses;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { capture.Dispose(); }
        finally
        {
            try { stream.StopAsync(advertiseEnd: hosted is null, slowTunnel: UsesBackup).AsTask().GetAwaiter().GetResult(); }
            finally { connection.Dispose(); }
        }
    }
}
