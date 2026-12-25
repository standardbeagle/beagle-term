using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>One host's answer to a question asked of several: its result, or why there is none.</summary>
/// <param name="Unsupported">Its session server is too old for the question. That is no fault.</param>
/// <param name="Away">It is not connected now, so it was not asked. That is no fault either.</param>
internal sealed record HostAnswer<T>(string HostKey, string Label, string Kind, T? Result, string? Error, bool Unsupported = false, bool Away = false) where T : class;

/// <summary>
/// The hosts this window is connected to: this computer's daemon, and each WSL/SSH daemon with a live bridge. One question can
/// be asked of them all, each within its own time. A host with no live bridge is not asked: asking never starts a connect.
/// </summary>
internal sealed class ConnectedHosts(Func<CancellationToken, Task<ISessionBridge>> local, SessionManagerBridgeResolver routes, string logName)
{
    internal static readonly TimeSpan PerHostBudget = TimeSpan.FromSeconds(15);
    internal const int MaxHostKeyChars = 512;
    internal const string NotConnected = "The host is not connected";

    /// <summary>What <paramref name="ask"/> brings from every host, or from <paramref name="onlyHost"/> alone (none when it is not connected).</summary>
    /// <param name="nameAway">Also list the hosts this window has sessions on that are not connected, as <see cref="HostAnswer{T}.Away"/>.</param>
    public async Task<IReadOnlyList<HostAnswer<T>>> AskAsync<T>(string? onlyHost,
        Func<ISessionBridge, CancellationToken, Task<(T? Result, string? Error, bool Unsupported)>> ask, bool nameAway = false) where T : class
    {
        var asks = new List<Task<HostAnswer<T>>>();
        if (onlyHost is null or TransportConfig.LocalConnectionKey)
            asks.Add(AskOneAsync(TransportConfig.LocalConnectionKey, "this computer", "local", local, ask));
        foreach (var (hostKey, config, bridge) in Others(onlyHost))
        {
            if (bridge is not null) asks.Add(AskOneAsync(hostKey, config.HostLabel, config.Kind, _ => Task.FromResult(bridge), ask));
            else if (nameAway) asks.Add(Task.FromResult(new HostAnswer<T>(hostKey, config.HostLabel, config.Kind, null, NotConnected, Away: true)));
        }
        return await Task.WhenAll(asks).ConfigureAwait(false);
    }

    /// <summary>The bridge to one host; null when it is not connected.</summary>
    public async Task<ISessionBridge?> BridgeOfAsync(string hostKey, CancellationToken ct) =>
        hostKey == TransportConfig.LocalConnectionKey ? await local(ct).ConfigureAwait(false) : Others(hostKey).Select(h => h.Bridge).FirstOrDefault();

    /// <summary>The other hosts, once per connection. No bridge: it is not connected now.</summary>
    private IEnumerable<(string HostKey, TransportConfig Config, ISessionBridge? Bridge)> Others(string? onlyHost)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { TransportConfig.LocalConnectionKey };
        foreach (var id in routes.AllManagerIds())
        {
            var route = routes.RouteFor(id);
            if (!route.IsKnown || !route.HasBridgeManager || route.Config.ServedByLocalDaemon) continue;
            if (route.Config.ConnectionKey is not { } hostKey || !seen.Add(hostKey)) continue;
            if (onlyHost is not null && onlyHost != hostKey) continue;
            yield return (hostKey, route.Config, route.Manager.CanReportConnectedBridge ? route.Manager.TryGetConnectedBridge(route.Config) : null);
        }
    }

    private async Task<HostAnswer<T>> AskOneAsync<T>(string hostKey, string label, string kind, Func<CancellationToken, Task<ISessionBridge>> bridgeOf,
        Func<ISessionBridge, CancellationToken, Task<(T? Result, string? Error, bool Unsupported)>> ask) where T : class
    {
        using var cts = new CancellationTokenSource(PerHostBudget);
        try
        {
            var bridge = await bridgeOf(cts.Token).ConfigureAwait(false);
            var (result, error, unsupported) = await ask(bridge, cts.Token).ConfigureAwait(false);
            return new(hostKey, label, kind, result, error, unsupported);
        }
        catch (OperationCanceledException)
        {
            return new(hostKey, label, kind, null, "The host did not answer in time");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[{logName}] {hostKey}: {ex.GetType().Name}");
            return new(hostKey, label, kind, null, "The host could not be asked");
        }
    }
}
