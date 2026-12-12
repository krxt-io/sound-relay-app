using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.WebSockets;
using System.Windows.Controls;
using SoundRelay;
using static Program;

internal static class TabChecks
{
    internal static async Task PublicAsync(RemoteCertificateValidationCallback? certificateValidation = null)
    {
        Process? host = null;
        var hostReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<Uri> browser = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var audio = new NoAudioDevices();
        var window = new MainWindow(audio, uri => browser.TrySetResult(uri), certificateValidation);
        window.Show();
        try
        {
            InternetChecks.SelectMode(window, "InternetMode");
            InternetChecks.SelectMode(window, "BrowserMode");
            var start = WindowChecks.Find<Button>(window, "ShareButton");
            var link = WindowChecks.Find<TextBox>(window, "ListeningLink");
            var detail = WindowChecks.Find<TextBlock>(window, "StatusDetail");
            var password = WindowChecks.Find<PasswordBox>(window, "ListeningPassword");
            password.Password = InternetChecks.TestPassword;
            Check(start.IsEnabled, "Browser audio must work without a Windows playback endpoint.");
            WindowChecks.Invoke(start);
            Uri cancelledCapture = await browser.Task.WaitAsync(TimeSpan.FromSeconds(10));
            WindowChecks.Invoke(start);
            await WaitUntil(() => start.IsEnabled && (string)start.Content == "_Start online sharing",
                "Canceling tab setup must return the app to ready.", 10000);
            using var http = new HttpClient();
            try
            {
                using var unexpectedlyOpen = await http.GetAsync(new Uri(cancelledCapture, "/"));
                throw new InvalidOperationException("Canceling tab setup left the publisher open.");
            }
            catch (HttpRequestException)
            {
                Pass("Canceling tab setup closes the loopback publisher without creating a public link");
            }
            browser = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var startup = Stopwatch.StartNew();
            WindowChecks.Invoke(start);
            Uri capture = await browser.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var denial = await http.GetAsync(new Uri(capture, "/capture"));
            Check(denial.StatusCode == HttpStatusCode.Forbidden, "The loopback publisher must reject unapproved requests.");
            Check(capture.IsLoopback && link.Text.Length == 0, "The private tab picker must stay local and precede the public link.");
            using var foreign = new ClientWebSocket();
            foreign.Options.SetRequestHeader("Origin", "https://example.invalid");
            try
            {
                await foreign.ConnectAsync(new UriBuilder(capture) { Scheme = "ws", Path = "/capture", Fragment = "" }.Uri,
                    CancellationToken.None);
                throw new InvalidOperationException("The local publisher accepted a cross-origin connection.");
            }
            catch (WebSocketException)
            {
                Pass("The local publisher rejects connections from other origins");
            }

            var launch = new ProcessStartInfo("node")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            launch.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "TabHostChecks.cjs"));
            launch.Environment["SOUND_RELAY_TEST_CAPTURE"] = capture.AbsoluteUri;
            host = new Process { StartInfo = launch };
            host.OutputDataReceived += (_, entry) =>
            {
                if (entry.Data == "CAPTURE READY") hostReady.TrySetResult();
                else if (entry.Data is not null) Console.WriteLine(entry.Data);
            };
            host.ErrorDataReceived += (_, entry) =>
            {
                if (entry.Data is not null) Console.Error.WriteLine(System.Text.RegularExpressions.Regex.Replace(
                    entry.Data, "#[a-fA-F0-9]{64}", "#[redacted]"));
            };
            Check(host.Start(), "Could not open the Chrome tab capture test.");
            host.BeginOutputReadLine();
            host.BeginErrorReadLine();
            var hostExited = host.WaitForExitAsync();
            Check(await Task.WhenAny(hostReady.Task, hostExited, Task.Delay(40000)) == hostReady.Task,
                "Chrome did not start sharing the selected tab.");
            var selectedAfter = startup.Elapsed.TotalSeconds;
            await WaitUntil(() => link.Text.Length > 0 || detail.Text.Length > 0, "The tab's public link did not open.", 105000);
            Check(link.Text.Length > 0, $"The tab's public link failed to open. {detail.Text}");
            Pass($"The tab was ready at {selectedAfter:F1} seconds and the verified link at {startup.Elapsed.TotalSeconds:F1} seconds");
            var invite = new Uri(link.Text);
            await InternetChecks.RunBrowser(invite, InternetChecks.TestPassword, async () =>
            {
                await host.StandardInput.WriteLineAsync("close-tab");
                await host.StandardInput.FlushAsync();
                await WaitUntil(() => link.Text.Length == 0 && start.IsEnabled &&
                    detail.Text.Contains("browser stopped sharing", StringComparison.Ordinal),
                    "Closing the selected tab must stop the desktop share.", 15000);
            }, tab: true);
            await hostExited.WaitAsync(TimeSpan.FromSeconds(10));
            Check(host.ExitCode == 0, "The tab publisher test failed.");
            Pass("The Windows app shared one real Chrome tab and stopped both listeners when that tab closed");
        }
        finally
        {
            if (host is not null)
            {
                if (!host.HasExited) host.Kill(entireProcessTree: true);
                host.Dispose();
            }
            window.Close();
            await WaitUntil(() => !window.IsVisible, "The tab test window did not finish closing.", 10000);
        }
    }

    private sealed class NoAudioDevices : IAudioSystem
    {
        public AudioSnapshot Discover() => new(null, []);
        public IDisposable Start(AudioDevice source, AudioDevice[] outputs, Action<string> interrupted) =>
            throw new InvalidOperationException("Browser capture must not use WASAPI output routing.");
        public IDisposable Capture(AudioDevice source, AudioSamples samples, Action<string> interrupted) =>
            throw new InvalidOperationException("Browser capture must not use WASAPI.");
    }
}
