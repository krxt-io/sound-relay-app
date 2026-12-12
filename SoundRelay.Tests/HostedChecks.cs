using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using SoundRelay;
using static Program;

internal static class HostedChecks
{
    internal static async Task ProxyAsync()
    {
        var origin = PublicTunnel.ConfiguredHttpsAddress("SOUND_RELAY_HOSTED_URL") ??
            throw new InvalidOperationException("Set SOUND_RELAY_HOSTED_URL to the deployment under test.");
        string? caFile = Environment.GetEnvironmentVariable("SOUND_RELAY_TEST_CA");
        using var ca = caFile is null ? null : X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(caFile));
        bool Validate(X509Certificate? certificate, X509Chain? supplied, SslPolicyErrors errors)
        {
            if (errors == SslPolicyErrors.None) return true;
            if (ca is null || certificate is not X509Certificate2 leaf || errors != SslPolicyErrors.RemoteCertificateChainErrors)
                return false;
            using var chain = new X509Chain();
        if (supplied is not null)
            foreach (var issuer in supplied.ChainElements.Cast<X509ChainElement>().Skip(1))
                chain.ChainPolicy.ExtraStore.Add(issuer.Certificate);
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(ca);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            return chain.Build(leaf);
        }

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var http = new HttpClient(new HttpClientHandler
        {
            UseProxy = false,
            ServerCertificateCustomValidationCallback = (_, certificate, chain, errors) => Validate(certificate, chain, errors)
        });
        using var health = await http.GetAsync(new Uri(origin, "/healthz"), limit.Token);
        Check(health.StatusCode == HttpStatusCode.NoContent && health.Headers.CacheControl?.NoStore == true,
            "HTTPS proxy must serve the uncached health endpoint.");
        await using var stream = await InternetStream.StartAsync(InternetChecks.TestPassword);
        stream.ConfigureQuality(AudioQuality.Music, backup: false);
        using var uplink = await HostedUplink.OpenAsync(origin, stream.RelayProof, _ => { }, limit.Token,
            (_, certificate, chain, errors) => Validate(certificate, chain, errors));
        stream.AttachRelay(uplink.Publish);
        var invite = stream.Invite(uplink.Address);
        using var page = await http.GetAsync(uplink.Address, limit.Token);
        Check(page.IsSuccessStatusCode, "The proxy did not serve the hosted listening page.");
        using var listener = new ClientWebSocket();
        listener.Options.RemoteCertificateValidationCallback = (_, certificate, chain, errors) => Validate(certificate, chain, errors);
        await listener.ConnectAsync(new UriBuilder(invite)
        {
            Scheme = "wss", Path = invite.AbsolutePath + "/stream", Query = "audio=opus", Fragment = ""
        }.Uri, limit.Token);
        await listener.SendAsync(Encoding.ASCII.GetBytes(stream.RelayProof).AsMemory(), WebSocketMessageType.Text, true, limit.Token);
        byte[] packet = new byte[1400];
        var ready = await listener.ReceiveAsync(packet.AsMemory(), limit.Token);
        Check(packet.AsSpan(0, ready.Count).SequenceEqual("ready-opus"u8), "The proxy did not forward listening authorization.");
        var tone = new HardwareChecks.StereoTone();
        byte[] samples = new byte[960 * 2 * sizeof(float)];
        tone.Read(samples);
        stream.Publish(samples);
        var audio = await listener.ReceiveAsync(packet.AsMemory(), limit.Token);
        Check(audio.MessageType == WebSocketMessageType.Binary && audio.EndOfMessage && audio.Count is > 32 and <= 1307,
            "The proxy did not forward the encrypted Opus packet.");
        uplink.Dispose();
        using var ended = await http.GetAsync(uplink.Address, limit.Token);
        Check(ended.StatusCode == HttpStatusCode.NotFound, "The deployed relay did not revoke the link.");
        Pass("Deployment HTTPS works end to end for health, the listener page, Opus relay, and revocation");
    }

    internal static async Task RunAsync(bool soak, bool tab)
    {
        string assembly = Environment.GetEnvironmentVariable("SOUND_RELAY_TEST_RELAY_DLL") ??
            throw new InvalidOperationException("Set SOUND_RELAY_TEST_RELAY_DLL to the built relay DLL.");
        string folder = Directory.CreateTempSubdirectory("sound-relay-test-").FullName;
        string? previousToken = Environment.GetEnvironmentVariable("SOUND_RELAY_HOSTED_TOKEN");
        string? previousTls = Environment.GetEnvironmentVariable("SOUND_RELAY_TEST_LOCAL_TLS");
        string? previousPin = Environment.GetEnvironmentVariable("SOUND_RELAY_TEST_LOCAL_PIN");
        string? previousPool = Environment.GetEnvironmentVariable("SOUND_RELAY_HOSTED_URLS");
        string? previousUrl = Environment.GetEnvironmentVariable("SOUND_RELAY_HOSTED_URL");
        string? previousPublicUrl = Environment.GetEnvironmentVariable("SOUND_RELAY_PUBLIC_URL");
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
        string password = RandomNumberGenerator.GetHexString(32);
        string certFile = Path.Combine(folder, "test.pfx");
        string tokenFile = Path.Combine(folder, "publisher-token");
        await File.WriteAllBytesAsync(certFile, certificate.Export(X509ContentType.Pfx, password));
        string token = RandomNumberGenerator.GetHexString(64);
        await File.WriteAllTextAsync(tokenFile, token + "\n");
        var portFinder = new TcpListener(IPAddress.Loopback, 0);
        portFinder.Start();
        int port = ((IPEndPoint)portFinder.LocalEndpoint).Port;
        portFinder.Stop();
        var address = new Uri($"https://localhost:{port}");
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(assembly);
        start.Environment["ASPNETCORE_URLS"] = address.AbsoluteUri;
        start.Environment["ASPNETCORE_Kestrel__Certificates__Default__Path"] = certFile;
        start.Environment["ASPNETCORE_Kestrel__Certificates__Default__Password"] = password;
        start.Environment.Remove("SOUND_RELAY_HOSTED_TOKEN");
        start.Environment["SOUND_RELAY_HOSTED_TOKEN_FILE"] = tokenFile;
        var server = StartServer();
        string fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        bool Match(X509Certificate? other) => other?.GetCertHashString(HashAlgorithmName.SHA256) == fingerprint;
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            using var http = new HttpClient(new HttpClientHandler
            {
                UseProxy = false,
                ServerCertificateCustomValidationCallback = (_, cert, _, _) => Match(cert)
            });
            while (true)
            {
                Check(!server.HasExited, "The hosted relay exited during startup.");
                try
                {
                    using var response = await http.GetAsync(new Uri(address, "/healthz"), limit.Token);
                    if (response.StatusCode == HttpStatusCode.NoContent)
                    {
                        Check(response.Headers.CacheControl?.NoStore == true, "Health responses must not be cached.");
                        break;
                    }
                }
                catch (HttpRequestException) { }
                await Task.Delay(100, limit.Token);
            }
            Pass("The relay started with a token file and returned a cache-safe health response");
            using (var unauthenticated = new ClientWebSocket())
            {
                unauthenticated.Options.RemoteCertificateValidationCallback = (_, cert, _, _) => Match(cert);
                try
                {
                    await unauthenticated.ConnectAsync(new UriBuilder(address)
                    {
                        Scheme = "wss", Path = "/s/" + new string('0', 32) + "/publish"
                    }.Uri, limit.Token);
                    throw new InvalidOperationException("The relay accepted a publisher without a token.");
                }
                catch (WebSocketException) { Pass("The hosted relay requires a publishing token"); }
            }
            Environment.SetEnvironmentVariable("SOUND_RELAY_HOSTED_TOKEN", token);
            Environment.SetEnvironmentVariable("SOUND_RELAY_TEST_LOCAL_TLS", "1");
            Environment.SetEnvironmentVariable("SOUND_RELAY_TEST_LOCAL_PIN",
                Convert.ToBase64String(SHA256.HashData(rsa.ExportSubjectPublicKeyInfo())));
            if (tab)
            {
                Environment.SetEnvironmentVariable("SOUND_RELAY_HOSTED_URL", null);
                Environment.SetEnvironmentVariable("SOUND_RELAY_PUBLIC_URL", null);
                Environment.SetEnvironmentVariable("SOUND_RELAY_HOSTED_URLS", address.AbsoluteUri);
                await TabChecks.PublicAsync((_, cert, _, _) => Match(cert));
                return;
            }
            await using var stream = await InternetStream.StartAsync(InternetChecks.TestPassword);
            stream.ConfigureQuality(AudioQuality.Music, backup: false);
            using var uplink = await HostedUplink.OpenAsync(address, stream.RelayProof,
                message => Console.Error.WriteLine(message), limit.Token, (_, cert, _, _) => Match(cert));
            stream.AttachRelay(uplink.Publish);
            var invite = stream.Invite(uplink.Address);
            using var loadLimit = new CancellationTokenSource(TimeSpan.FromSeconds(soak ? 85 : 15));
            await VerifyCapacity(stream, invite, Match, soak, loadLimit.Token);
            server.Kill(entireProcessTree: true);
            await server.WaitForExitAsync();
            server.Dispose();
            server = StartServer();
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (true)
            {
                try
                {
                    using var restored = await http.GetAsync(uplink.Address, recovery.Token);
                    if (restored.IsSuccessStatusCode) break;
                }
                catch (HttpRequestException) { }
                await Task.Delay(150, recovery.Token);
            }
            Check(invite == stream.Invite(uplink.Address), "An uplink retry must preserve the whole listening URL.");
            Pass("Restarting the relay server restored the same listening URL and password");
            using var stop = new CancellationTokenSource();
            var running = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
                var tone = new HardwareChecks.StereoTone();
                var samples = new byte[960 * 2 * sizeof(float)];
                while (await timer.WaitForNextTickAsync(stop.Token))
                {
                    tone.Read(samples);
                    stream.Publish(samples);
                }
            });
            try
            {
                await InternetChecks.RunBrowser(invite, InternetChecks.TestPassword, async () =>
                {
                    await WaitUntil(() => uplink.ListenerCount == 2, "The host did not count both relay listeners.", 10000);
                    await stop.CancelAsync();
                    uplink.Dispose();
                    using var ended = await http.GetAsync(uplink.Address);
                    Check(ended.StatusCode == HttpStatusCode.NotFound, "The relay must revoke the invite before acknowledging stop.");
                });
            }
            finally
            {
                await stop.CancelAsync();
                try { await running; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
            Pass("One TLS uplink fed two hosted browser listeners and stopping revoked the room");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SOUND_RELAY_HOSTED_TOKEN", previousToken);
            Environment.SetEnvironmentVariable("SOUND_RELAY_TEST_LOCAL_TLS", previousTls);
            Environment.SetEnvironmentVariable("SOUND_RELAY_TEST_LOCAL_PIN", previousPin);
            Environment.SetEnvironmentVariable("SOUND_RELAY_HOSTED_URLS", previousPool);
            Environment.SetEnvironmentVariable("SOUND_RELAY_HOSTED_URL", previousUrl);
            Environment.SetEnvironmentVariable("SOUND_RELAY_PUBLIC_URL", previousPublicUrl);
            if (!server.HasExited) { server.Kill(entireProcessTree: true); await server.WaitForExitAsync(); }
            server.Dispose();
            File.Delete(certFile);
            File.Delete(tokenFile);
            Directory.Delete(folder);
        }

        Process StartServer() => Process.Start(start) ?? throw new InvalidOperationException("Could not start the hosted relay.");
    }

    private static async Task VerifyCapacity(InternetStream stream, Uri invite, Func<X509Certificate?, bool> match,
        bool soak, CancellationToken token)
    {
        Uri endpoint = new UriBuilder(invite) { Scheme = "wss", Path = invite.AbsolutePath + "/stream", Query = "audio=opus", Fragment = "" }.Uri;
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(InternetChecks.TestPassword, Convert.FromHexString(invite.Fragment[1..]),
            InternetStream.PasswordRounds, HashAlgorithmName.SHA256, 64);
        byte[] proof = Encoding.ASCII.GetBytes(Convert.ToHexString(key.AsSpan(32)));
        var connections = new List<ClientWebSocket>();
        try
        {
            for (int i = 0; i < 8; i++)
            {
                var socket = NewSocket();
                connections.Add(socket);
                await socket.ConnectAsync(endpoint, token);
                await socket.SendAsync(proof.AsMemory(), WebSocketMessageType.Text, true, token);
                var response = new byte[16];
                var hello = await socket.ReceiveAsync(response.AsMemory(), token);
                Check(response.AsSpan(0, hello.Count).SequenceEqual("ready-opus"u8), "The relay must allow eight listeners.");
            }
            using var extra = NewSocket();
            try
            {
                await extra.ConnectAsync(endpoint, token);
                throw new InvalidOperationException("The relay accepted a ninth listener.");
            }
            catch (WebSocketException) { }

            int frames = soak ? 3000 : 30;
            var meter = Stopwatch.StartNew();
            var readers = connections.Select(async socket =>
            {
                int packets = 0;
                var buffer = new byte[1400];
                while (packets < frames)
                {
                    var message = await socket.ReceiveAsync(buffer.AsMemory(), token);
                    Check(message.MessageType != WebSocketMessageType.Close, "A relay listener disconnected under load.");
                    if (message.MessageType != WebSocketMessageType.Binary) continue;
                    Check(message.EndOfMessage && message.Count is > 32 and <= 1307, "The relay must deliver complete Opus packets.");
                    packets++;
                }
            }).ToArray();
            var oscillator = new HardwareChecks.StereoTone();
            var pcm = new byte[960 * 2 * sizeof(float)];
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
            for (int i = 0; i < frames; i++)
            {
                await timer.WaitForNextTickAsync(token);
                oscillator.Read(pcm);
                stream.Publish(pcm);
            }
            await Task.WhenAll(readers);
            Pass($"Eight listeners each received {frames} Opus packets in {meter.Elapsed.TotalSeconds:F1} seconds");
        }
        finally { foreach (var socket in connections) socket.Dispose(); }
        Pass("The hosted relay admits eight listeners and refuses the ninth");

        ClientWebSocket NewSocket()
        {
            var socket = new ClientWebSocket();
            socket.Options.RemoteCertificateValidationCallback = (_, cert, _, _) => match(cert);
            return socket;
        }
    }
}
