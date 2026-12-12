using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Controls;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using NAudio.CoreAudioApi;
using SoundRelay;
using static Program;

internal static class InternetChecks
{
    internal const string TestPassword = "Lake radio 27 - été";

    internal static async Task ProtocolAsync(bool checkDesktop = true)
    {
        Check(PublicTunnel.IsRateLimit("quick tunnel provisioning failed with status 429") &&
            !PublicTunnel.IsRateLimit("quick tunnel provisioning failed with status 4290") &&
            !PublicTunnel.IsRateLimit("quick tunnel provisioning failed with status 503"), "Only a 429 should trigger rate-limit cooldown.");
        Pass("A simulated Cloudflare 429 is recognized separately from an ordinary startup failure");
        const string eventPrefix = "{\"type\":\"run.localhost.tunnel.registered\",\"subject\":\"";
        Check(PublicTunnel.ReadBackupAddress(eventPrefix + "audio-test.app.lhr.life\"}")?.AbsoluteUri ==
            "https://audio-test.app.lhr.life/", "The backup tunnel must accept its registered HTTPS hostname.");
        foreach (string invalid in new[] { "app.lhr.life", "fake.app.lhr.life.example.org", "fake.app.lhr.life:443", "fake.app.lhr.life/path" })
            Check(PublicTunnel.ReadBackupAddress(eventPrefix + invalid + "\"}") is null,
                "Only allocated backup hostnames may become listening links.");
        Check(PublicTunnel.ReadBackupAddress("{\"type\":\"run.localhost.tunnel.notice\",\"subject\":\"audio-test.app.lhr.life\"}") is null,
            "A status notice must not create a link.");
        Pass("The backup connector accepts only its registered public HTTPS hostname");
        await using var stream = await InternetStream.StartAsync(TestPassword);
        Uri invite = stream.Invite(stream.LocalAddress);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var cancellationToken = limit.Token;
        using var http = new HttpClient();
        using var page = await http.GetAsync(stream.LocalAddress, cancellationToken);
        Check(page.IsSuccessStatusCode && page.Headers.CacheControl?.NoStore == true, "The listener page must be served without caching.");
        Check(page.Headers.TryGetValues("X-Sound-Relay-Ready", out var readiness) && readiness.Single() == stream.ReadinessId,
            "The listener page must identify this session during the public readiness check.");
        string html = await page.Content.ReadAsStringAsync(cancellationToken);
        Check(!html.Contains(invite.Fragment[1..], StringComparison.Ordinal) &&
            !html.Contains(TestPassword, StringComparison.Ordinal) &&
            !Uri.UnescapeDataString(invite.AbsoluteUri).Contains(TestPassword, StringComparison.Ordinal),
            "The password must not appear in the page or invite.");
        foreach (string path in new[] { "/docs", "/capture", "/capture.js", "/pcm.js" })
        {
            using var privatePath = await http.GetAsync(new Uri(stream.LocalAddress, path), cancellationToken);
            Check(privatePath.StatusCode == HttpStatusCode.NotFound, "The listener server must not expose host assets or capture.");
        }
        Pass("The public server exposes only listener assets and the invite never contains the password");

        byte[] salt = Convert.FromHexString(invite.Fragment[1..]);
        byte[] wrong = Rfc2898DeriveBytes.Pbkdf2("An incorrect password", salt, InternetStream.PasswordRounds, HashAlgorithmName.SHA256, 64);

        using var unauthorized = NewSocket();
        await Connect(unauthorized, invite, cancellationToken);
        await unauthorized.SendAsync(Encoding.ASCII.GetBytes(Convert.ToHexString(wrong.AsSpan(32))).AsMemory(),
            WebSocketMessageType.Text, true, cancellationToken);
        var denied = await unauthorized.ReceiveAsync(new byte[20].AsMemory(), cancellationToken);
        Check(denied.MessageType == WebSocketMessageType.Close && unauthorized.CloseStatus == WebSocketCloseStatus.PolicyViolation
            && stream.ListenerCount == 0, "Invalid proofs must receive no audio.");
        Pass("A valid link with the wrong password receives no audio");

        byte[] material = Rfc2898DeriveBytes.Pbkdf2(TestPassword, salt, InternetStream.PasswordRounds, HashAlgorithmName.SHA256, 64);
        byte[] proof = Encoding.ASCII.GetBytes(Convert.ToHexString(material.AsSpan(32)));
        using var first = NewSocket();
        using var second = NewSocket();
        foreach (var client in new[] { first, second })
        {
            await Connect(client, invite, cancellationToken);
            await client.SendAsync(proof.AsMemory(0, 32), WebSocketMessageType.Text, false, cancellationToken);
            await client.SendAsync(proof.AsMemory(32), WebSocketMessageType.Text, true, cancellationToken);
            var ready = new byte[20];
            var hello = await client.ReceiveAsync(ready.AsMemory(), cancellationToken);
            Check(hello.MessageType == WebSocketMessageType.Text && Encoding.ASCII.GetString(ready, 0, hello.Count) == "ready",
                "A valid listening link should join.");
        }
        await WaitUntil(() => stream.ListenerCount == 2, "Both listeners should join independently.");

        short[] expected = [8192, -16384, 32767, -32768, 0, 0];
        float[] raw = [0.25f, -0.5f, 1.1f, -1.1f, float.NaN, 0];
        stream.Publish(MemoryMarshal.AsBytes(raw.AsSpan()));
        using var cipher = new AesGcm(material.AsSpan(0, 32), InternetStream.TagSize);
        foreach (var client in new[] { first, second })
        {
            var packet = new byte[256];
            var frame = await client.ReceiveAsync(packet.AsMemory(), cancellationToken);
            int bytes = expected.Length * sizeof(short);
            Check(frame.MessageType == WebSocketMessageType.Binary && frame.EndOfMessage &&
                frame.Count == InternetStream.NonceSize + InternetStream.TagSize + bytes, "Invalid encrypted audio packet.");
            var pcm = new byte[bytes];
            cipher.Decrypt(packet.AsSpan(0, InternetStream.NonceSize),
                packet.AsSpan(InternetStream.NonceSize, bytes),
                packet.AsSpan(InternetStream.NonceSize + bytes, InternetStream.TagSize), pcm);
            Check(MemoryMarshal.Cast<byte, short>(pcm.AsSpan()).SequenceEqual(expected),
                "Each listener should receive the expected stereo PCM samples.");
        }
        Pass("Two independent listeners decrypt the exact stereo samples");
        var ping = new byte[16];
        var heartbeat = await second.ReceiveAsync(ping.AsMemory(), cancellationToken);
        Check(heartbeat.MessageType == WebSocketMessageType.Text && Encoding.ASCII.GetString(ping, 0, heartbeat.Count) == "ping",
            "An idle share must still send its heartbeat.");
        Pass("An idle share keeps browser connections alive with a heartbeat");

        var typicalFrame = new byte[960 * 2 * sizeof(float)];
        for (int i = 0; i < 16; i++) stream.Publish(typicalFrame);
        long before = GC.GetAllocatedBytesForCurrentThread();
        const int frames = 128;
        for (int i = 0; i < frames; i++) stream.Publish(typicalFrame);
        long bytesPerFrame = (GC.GetAllocatedBytesForCurrentThread() - before) / frames;
        Check(bytesPerFrame < 6000, "Publishing a typical stereo frame should avoid allocating a second PCM buffer.");
        Pass($"Publishing stereo audio to two listeners allocated {bytesPerFrame:N0} bytes per 20 ms frame");

        first.Abort();
        await WaitUntil(() => stream.ListenerCount == 1, "Leaving should release the listener slot.");
        Check(second.State == WebSocketState.Open, "One listener leaving should keep the remaining listener connected.");
        await stream.DisposeAsync();
        using var closed = NewSocket();
        try
        {
            await Connect(closed, invite, cancellationToken);
            throw new InvalidOperationException("A stopped session accepted its old link.");
        }
        catch (WebSocketException)
        {
            Pass("Leaving frees a listener slot and stopping invalidates the listening link");
        }

        await CompactAudioAsync(cancellationToken);
        if (checkDesktop) await MissingHelperAsync();
    }

    private static async Task CompactAudioAsync(CancellationToken token)
    {
        await using var stream = await InternetStream.StartAsync(TestPassword, token);
        stream.UseCompactAudio();
        Uri invite = stream.Invite(stream.LocalAddress);
        byte[] material = Rfc2898DeriveBytes.Pbkdf2(TestPassword, Convert.FromHexString(invite.Fragment[1..]),
            InternetStream.PasswordRounds, HashAlgorithmName.SHA256, 64);
        using var listener = NewSocket();
        await Connect(listener, invite, token);
        byte[] proof = Encoding.ASCII.GetBytes(Convert.ToHexString(material.AsSpan(32)));
        await listener.SendAsync(proof.AsMemory(), WebSocketMessageType.Text, true, token);
        var buffer = new byte[256];
        var ready = await listener.ReceiveAsync(buffer.AsMemory(), token);
        Check(ready.MessageType == WebSocketMessageType.Text && Encoding.ASCII.GetString(buffer, 0, ready.Count) == "ready-compact",
            "The listener must know which packet format to decode.");
        float[] stereo = [0.75f, -0.75f, 1.25f, -1.25f, 0, 0];
        stream.Publish(MemoryMarshal.AsBytes(stereo.AsSpan()));
        var frame = await listener.ReceiveAsync(buffer.AsMemory(), token);
        Check(frame.MessageType == WebSocketMessageType.Binary && frame.Count == InternetStream.NonceSize + InternetStream.TagSize + 4,
            "The backup should encode two channels in each downsampled frame.");
        using var cipher = new AesGcm(material.AsSpan(0, 32), InternetStream.TagSize);
        var decoded = new byte[4];
        cipher.Decrypt(buffer.AsSpan(0, InternetStream.NonceSize), buffer.AsSpan(InternetStream.NonceSize, 4),
            buffer.AsSpan(InternetStream.NonceSize + 4, InternetStream.TagSize), decoded);
        Check(decoded.AsSpan().SequenceEqual(new byte[] { 0x80, 0x00, 0xFF, 0xFF }),
            "Downsampling, stereo order, and μ-law values must match the backup format.");
        Pass("The backup preserves stereo order and encrypts the expected low-bandwidth audio");
    }

    private static async Task MissingHelperAsync()
    {
        string? previous = Environment.GetEnvironmentVariable("SOUND_RELAY_TUNNEL_EXE");
        Environment.SetEnvironmentVariable("SOUND_RELAY_TUNNEL_EXE", Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "cloudflared.exe"));
        var audio = new TestAudio();
        var window = new MainWindow(audio);
        window.Show();
        try
        {
            SelectOnline(window);
            var share = WindowChecks.Find<Button>(window, "ShareButton");
            var detail = WindowChecks.Find<TextBlock>(window, "StatusDetail");
            var password = WindowChecks.Find<PasswordBox>(window, "ListeningPassword");
            Check(share.IsEnabled, "A single active source should be enough for online sharing.");
            password.Password = "too short";
            Check(!share.IsEnabled, "Online sharing must require a valid password.");
            password.Password = TestPassword;
            Check(share.IsEnabled, "A valid password should enable online sharing.");
            WindowChecks.Invoke(share);
            await WaitUntil(() => detail.Text.Contains("helper is missing", StringComparison.Ordinal) && share.IsEnabled,
                "A missing internet helper should produce an actionable error.");
            Check(audio.Captures == 0 && WindowChecks.Find<TextBox>(window, "ListeningLink").Text.Length == 0,
                "A failed tunnel must not start capture or reveal a link.");
            Pass("A failed internet connection shows recovery without capturing any sound");
        }
        finally
        {
            window.Close();
            Environment.SetEnvironmentVariable("SOUND_RELAY_TUNNEL_EXE", previous);
        }
    }

    internal static async Task BrowserAsync()
    {
        var audio = new WindowsAudioSystem();
        var source = audio.Discover().DefaultOutput ?? throw new InvalidOperationException("Connect a playback device for the browser audio test.");
        using var devices = new MMDeviceEnumerator();
        using var endpoint = devices.GetDevice(source.Id);
        await using var stream = await InternetStream.StartAsync(TestPassword);
        using var capture = audio.Capture(source, stream.Publish, _ => { });
        using var tone = HardwareChecks.StartTone(endpoint);
        await RunBrowser(stream.Invite(stream.LocalAddress), TestPassword, async () =>
        {
            Check(stream.ListenerCount == 2, "The local browser should have two authenticated listeners.");
            await stream.DisposeAsync();
        });
        Pass($"Windows WASAPI capture on {source.Name} reached browser playback");
    }

    internal static async Task PublicAsync()
    {
        var audio = new TestAudio();
        var window = new MainWindow(audio);
        window.Show();
        try
        {
            SelectOnline(window);
            var share = WindowChecks.Find<Button>(window, "ShareButton");
            var link = WindowChecks.Find<TextBox>(window, "ListeningLink");
            var state = WindowChecks.Find<TextBlock>(window, "StateLabel");
            var detail = WindowChecks.Find<TextBlock>(window, "StatusDetail");
            var password = WindowChecks.Find<PasswordBox>(window, "ListeningPassword");
            password.Password = TestPassword;
            WindowChecks.Invoke(share);
            await WaitUntil(() => (string)share.Content == "_Cancel", "Online startup should be cancelable.");
            WindowChecks.Invoke(share);
            await WaitUntil(() => (string)share.Content == "_Start online sharing" && share.IsEnabled,
                "Cancel did not return the app to the ready state.", 10000);
            Check(audio.Captures == 0 && link.Text.Length == 0, "Canceled startup must not capture or expose a link.");
            Pass("Canceling an online start releases it without capturing audio");

            var startup = Stopwatch.StartNew();
            WindowChecks.Invoke(share);
            await WaitUntil(() => link.Text.Length > 0 || detail.Text.Length > 0, "The public share did not open.", 105000);
            startup.Stop();
            Check(link.Text.Length > 0 && detail.Text.Length == 0, $"Cloudflare did not start. {detail.Text}");
            var invite = new Uri(link.Text);
            Check(invite.Scheme == "https" &&
                (invite.Host.EndsWith(".trycloudflare.com", StringComparison.Ordinal) || invite.Host.EndsWith(".app.lhr.life", StringComparison.Ordinal)) &&
                audio.Captures == 1,
                "Online sharing must create a public HTTPS link and start one capture.");
            string? provider = Environment.GetEnvironmentVariable("SOUND_RELAY_PROVIDER");
            Check(provider switch
            {
                "backup" => invite.Host.EndsWith(".app.lhr.life", StringComparison.Ordinal),
                "cloudflare" => invite.Host.EndsWith(".trycloudflare.com", StringComparison.Ordinal),
                _ => true
            }, "The selected public smoke test must use its configured provider.");
            Pass($"The desktop published a reachable link in {startup.Elapsed.TotalSeconds:F1} seconds");
            Check(!password.IsEnabled, "The password must stay fixed while sharing.");
            await RunBrowser(invite, TestPassword, async () =>
            {
                await WaitUntil(() => state.Text == "2 listeners connected", "The desktop app did not report both listeners.", 6000);
                WindowChecks.Invoke(share);
                await WaitUntil(() => (string)share.Content == "_Start online sharing" && link.Text.Length == 0 && audio.Disposals == 1,
                    "Stopping the public share did not release audio and clear the invite.", 12000);
                Check(password.IsEnabled && password.Password != TestPassword, "Stopping must rotate the password for the next session.");
            });
            Pass("Desktop start, public HTTPS relay, two browser listeners and desktop stop completed end to end");
        }
        finally
        {
            window.Close();
            await WaitUntil(() => !window.IsVisible, "The online test window did not finish closing.", 10000);
        }
    }

    internal static void SavePreview(string path)
    {
        var window = new MainWindow();
        window.Show();
        try
        {
            SelectOnline(window);
            WindowChecks.SavePreview(window, path);
        }
        finally { window.Close(); }
    }

    private static void SelectOnline(MainWindow window)
    {
        SelectMode(window, "InternetMode");
    }

    internal static void SelectMode(MainWindow window, string name)
    {
        var mode = WindowChecks.Find<RadioButton>(window, name);
        var peer = new RadioButtonAutomationPeer(mode);
        ((ISelectionItemProvider)peer.GetPattern(PatternInterface.SelectionItem)!).Select();
    }

    private static ClientWebSocket NewSocket()
    {
        var client = new ClientWebSocket();
        client.Options.Proxy = null;
        return client;
    }

    private static Task Connect(ClientWebSocket socket, Uri invite, CancellationToken token) =>
        socket.ConnectAsync(new UriBuilder(invite) { Scheme = "ws", Path = "/stream", Fragment = "" }.Uri, token);

    internal static async Task RunBrowser(Uri invite, string password, Func<Task> stop, bool tab = false)
    {
        string script = Environment.GetEnvironmentVariable("SOUND_RELAY_BROWSER_TEST") ??
            Path.Combine(AppContext.BaseDirectory, "ListenerChecks.cjs");
        var start = new ProcessStartInfo("node")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(script);
        start.Environment["SOUND_RELAY_TEST_LINK"] = invite.AbsoluteUri;
        start.Environment["SOUND_RELAY_TEST_PASSWORD"] = password;
        if (tab) start.Environment["SOUND_RELAY_TEST_TAB"] = "1";
        using var browser = new Process { StartInfo = start };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        browser.OutputDataReceived += (_, line) =>
        {
            if (line.Data is null) return;
            Console.WriteLine(line.Data);
            if (line.Data == "BROWSER READY") ready.TrySetResult();
        };
        browser.ErrorDataReceived += (_, line) =>
        {
            if (line.Data is not null) Console.Error.WriteLine(Regex.Replace(line.Data, "#[a-fA-F0-9]{64}", "#[redacted]"));
        };
        Check(browser.Start(), "Could not start the browser test.");
        browser.BeginOutputReadLine();
        browser.BeginErrorReadLine();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(125));
        try
        {
            var exited = browser.WaitForExitAsync(timeout.Token);
            if (await Task.WhenAny(exited, ready.Task) != ready.Task)
                throw new InvalidOperationException("The browser test ended before it played the stereo test signal.");
            await stop();
            await exited;
            Check(browser.ExitCode == 0, $"Browser test failed with code {browser.ExitCode}.");
        }
        finally
        {
            if (!browser.HasExited) browser.Kill(entireProcessTree: true);
        }
    }

    private sealed class TestAudio : IAudioSystem
    {
        private static readonly AudioDevice Source = new("test-source", "Synthetic audio source");
        private int captures, disposals;
        internal int Captures => Volatile.Read(ref captures);
        internal int Disposals => Volatile.Read(ref disposals);
        public AudioSnapshot Discover() => new(Source, [Source]);
        public IDisposable Start(AudioDevice source, AudioDevice[] outputs, Action<string> interrupted) => throw new NotSupportedException();

        public IDisposable Capture(AudioDevice source, AudioSamples samples, Action<string> interrupted)
        {
            Check(source == Source, "The online test must use its synthetic source.");
            Interlocked.Increment(ref captures);
            return new ToneCapture(samples, () => Interlocked.Increment(ref disposals));
        }

        private sealed class ToneCapture : IDisposable
        {
            private readonly AudioSamples callback;
            private readonly Action closed;
            private readonly CancellationTokenSource stop = new();
            private readonly Task running;

            internal ToneCapture(AudioSamples callback, Action closed)
            {
                this.callback = callback;
                this.closed = closed;
                running = Task.Run(FeedAsync);
            }

            private async Task FeedAsync()
            {
                var oscillator = new HardwareChecks.StereoTone();
                var block = new byte[960 * 8];
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
                while (await timer.WaitForNextTickAsync(stop.Token))
                {
                    oscillator.Read(block);
                    callback(block);
                }
            }

            public void Dispose()
            {
                stop.Cancel();
                try { running.GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { }
                finally { stop.Dispose(); closed(); }
            }
        }
    }
}
