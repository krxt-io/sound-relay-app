using System.IO;
using System.Windows;
using SoundRelay;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("--ci"))
        {
            BufferChecks.Run();
            AudioQualityChecks.RunAsync().GetAwaiter().GetResult();
            InternetChecks.ProtocolAsync(checkDesktop: false).GetAwaiter().GetResult();
            return 0;
        }

        if (args.Contains("--devices"))
        {
            var snapshot = new WindowsAudioSystem().Discover();
            foreach (var device in snapshot.Devices)
                Console.WriteLine($"{(device == snapshot.DefaultOutput ? "*" : " ")} {device.Name}");
            return 0;
        }

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, _) =>
        {
            try
            {
                if (args.Contains("--audio"))
                    await HardwareChecks.Run();
                else if (args.Contains("--internet-browser"))
                    await InternetChecks.BrowserAsync();
                else if (args.Contains("--internet-public"))
                    await InternetChecks.PublicAsync();
                else if (args.Contains("--internet-tab"))
                    await TabChecks.PublicAsync();
                else if (args.Contains("--hosted"))
                    await HostedChecks.RunAsync(args.Contains("--soak"), args.Contains("--tab"));
                else if (args.Contains("--hosted-proxy"))
                    await HostedChecks.ProxyAsync();
                else if (Array.Find(args, arg => arg.StartsWith("--preview-online=", StringComparison.Ordinal)) is { } onlinePreview)
                    InternetChecks.SavePreview(Path.GetFullPath(onlinePreview[17..]));
                else
                {
                    BufferChecks.Run();
                    string? preview = Array.Find(args, arg => arg.StartsWith("--preview=", StringComparison.Ordinal))?[10..];
                    await WindowChecks.Run(preview is null ? null : Path.GetFullPath(preview));
                    await InternetChecks.ProtocolAsync();
                }
                app.Shutdown(0);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                app.Shutdown(1);
            }
        };
        return app.Run();
    }

    internal static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }

    internal static async Task WaitUntil(Func<bool> condition, string description, int timeoutMs = 4000)
    {
        using var limit = new CancellationTokenSource(timeoutMs);
        while (!condition())
        {
            try { await Task.Delay(25, limit.Token); }
            catch (OperationCanceledException) { throw new TimeoutException(description); }
        }
    }

    internal static void Pass(string name) => Console.WriteLine($"PASS {name}");
}
