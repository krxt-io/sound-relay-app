using System.Diagnostics.Tracing;

namespace SoundRelay;

[EventSource(Name = "SoundRelay-Connection")]
internal sealed class ConnectionDiagnostics : EventSource
{
    internal static readonly ConnectionDiagnostics Log = new();

    [Event(1)]
    public void Link(int elapsedMilliseconds, string route) => WriteEvent(1, elapsedMilliseconds, route);

    [Event(2)]
    public void ProviderUnavailable(string provider, string reason) => WriteEvent(2, provider, reason);
}
