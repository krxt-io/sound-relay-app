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
    internal static async Task ProtocolAsync(bool checkDesktop = true)
    {
        await using var stream = await InternetStream.StartAsync();
        Uri invite = stream.Invite(stream.LocalAddress);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var cancellationToken = limit.Token;
        using var http = new HttpClient();
        using var page = await http.GetAsync(stream.LocalAddress, cancellationToken);
        Check(page.IsSuccessStatusCode && page.Headers.CacheControl?.NoStore == true, "The listener page must be served without caching.");
        Check(page.Headers.TryGetValues("X-Sound-Relay-Ready", out var readiness) && readiness.Single() == stream.ReadinessId,
            "The listener page must identify this session during the public readiness check.");
        Check(!((await page.Content.ReadAsStringAsync(cancellationToken)).Contains(invite.Fragment[1..], StringComparison.Ordinal)),
            "The HTTP listener page must not contain the key.");
        using var privatePath = await http.GetAsync(new Uri(stream.LocalAddress, "/docs"), cancellationToken);
        Check(privatePath.StatusCode == HttpStatusCode.NotFound, "The server must expose only its listener endpoints.");
        Pass("The public page serves only listener assets and never includes the invite key");

        using var unauthorized = NewSocket();
        await Connect(unauthorized, invite, cancellationToken);
        await unauthorized.SendAsync(new byte[64].AsMemory(), WebSocketMessageType.Text, true, cancellationToken);
        var denied = await unauthorized.ReceiveAsync(new byte[20].AsMemory(), cancellationToken);
        Check(denied.MessageType == WebSocketMessageType.Close && unauthorized.CloseStatus == WebSocketCloseStatus.PolicyViolation
            && stream.ListenerCount == 0, "Invalid proofs must receive no audio.");
        Pass("A wrong listening link is rejected before audio is sent");

        byte[] key = Convert.FromHexString(invite.Fragment[1..]);
        byte[] proof = Encoding.ASCII.GetBytes(Convert.ToHexString(SHA256.HashData(key)));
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
        using var cipher = new AesGcm(key, InternetStream.TagSize);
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

        if (checkDesktop) await MissingHelperAsync();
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
            Check(share.IsEnabled, "A single active source should be enough for online sharing.");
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
        await using var stream = await InternetStream.StartAsync();
        using var capture = audio.Capture(source, stream.Publish, _ => { });
        using var tone = HardwareChecks.StartTone(endpoint);
        await RunBrowser(stream.Invite(stream.LocalAddress), async () =>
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
            Check(invite.Scheme == "https" && invite.Host.EndsWith(".trycloudflare.com", StringComparison.Ordinal) && audio.Captures == 1,
                "Online sharing must create a public HTTPS link and start one capture.");
            Pass($"The desktop published a reachable link in {startup.Elapsed.TotalSeconds:F1} seconds");
            await RunBrowser(invite, async () =>
            {
                await WaitUntil(() => state.Text == "2 listeners connected", "The desktop app did not report both listeners.", 6000);
                WindowChecks.Invoke(share);
                await WaitUntil(() => (string)share.Content == "_Start online sharing" && link.Text.Length == 0 && audio.Disposals == 1,
                    "Stopping the public share did not release audio and clear the invite.", 12000);
            });
            Pass("Desktop start, public HTTPS relay, two browser listeners and desktop stop completed end to end");
        }
        finally
        {
            window.Close();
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
        var mode = WindowChecks.Find<RadioButton>(window, "InternetMode");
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

    private static async Task RunBrowser(Uri invite, Func<Task> stop)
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
