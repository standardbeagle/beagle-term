using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>One host this window is connected to, as its own daemon measured it — or why it could not.</summary>
/// <param name="ThisComputer">The host runs on this computer's hardware (<see cref="TransportConfig.RunsOnThisComputer"/>).</param>
/// <param name="OwnCpuCores">
/// For this computer's own row on a machine whose figures include its WSL VMs (Windows): its use less the
/// distros' — what the machine itself is doing. Null where that does not apply or a figure is missing.
/// </param>
internal sealed record HostRow(string Key, string Label, string Kind, bool ThisComputer, HostResourcesResponse? Reading, string? Error,
    double? OwnCpuCores = null, long? OwnMemUsedMb = null);

/// <summary>
/// The hosts that share one physical machine, in order (this computer first, then its distros), and that
/// machine's capacity: this computer's own cores and memory for its group, the largest reported otherwise.
/// </summary>
internal sealed record HostMachine(string Name, int? CapCores, long? CapMemMb, List<HostRow> Rows);

/// <summary>
/// <c>host:resources</c>: what every host this window is connected to is using, measured by that host's own
/// session server (<c>procinfo.host</c>, <see cref="ProcessInfoProxy.HostAsync"/>) — this computer's daemon and
/// each WSL/SSH daemon with a live bridge — grouped by the physical machine they share. A WSL distro is
/// grouped with this computer because its config says it runs here (<see cref="TransportConfig.RunsOnThisComputer"/>),
/// so no inventory is needed. A host with no live bridge is not connected to; a host that cannot answer says why.
/// </summary>
internal sealed class HostResourcesMessageHandler : IMessageHandler
{
    internal static readonly TimeSpan PerHostBudget = TimeSpan.FromSeconds(20);

    private readonly MessageSender _sender;
    private readonly Func<CancellationToken, Task<ISessionBridge>> _local;
    private readonly SessionManagerBridgeResolver _routes;

    public HostResourcesMessageHandler(MessageSender sender, Func<CancellationToken, Task<ISessionBridge>> localBridge,
        SessionManagerBridgeResolver routes)
    {
        _sender = sender;
        _local = localBridge;
        _routes = routes;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register) =>
        register("host:resources", HandleAsync);

    private async Task HandleAsync(JsonElement payload)
    {
        await HandlerYield.OffReadThread();
        var ids = RequestIds.From(payload);
        var containers = !(payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("containers", out var c) && c.ValueKind == JsonValueKind.False);
        try
        {
            var asks = new List<Task<HostRow>> { AskAsync(TransportConfig.LocalConnectionKey, "this computer", "local", true, ct => _local(ct), containers) };
            var seen = new HashSet<string>(StringComparer.Ordinal) { TransportConfig.LocalConnectionKey };
            foreach (var id in _routes.AllManagerIds())
            {
                var route = _routes.RouteFor(id);
                // One ask per connection, and only over a bridge that is already up: measuring must never start a connect.
                if (!route.IsKnown || !route.HasBridgeManager || route.Config.ServedByLocalDaemon) continue;
                if (route.Config.ConnectionKey is not { } key || !seen.Add(key)) continue;
                var bridge = route.Manager.CanReportConnectedBridge ? route.Manager.TryGetConnectedBridge(route.Config) : null;
                if (bridge is null) continue;
                asks.Add(AskAsync(key, route.Config.HostLabel, route.Config.Kind, route.Config.RunsOnThisComputer, _ => Task.FromResult(bridge), containers));
            }
            var rows = await Task.WhenAll(asks).ConfigureAwait(false);
            _sender.Reply("host:resources", ids, new Dictionary<string, object?> { ["machines"] = Group(rows) });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[HostResourcesMessageHandler] host:resources failed: {ex.GetType().Name}");
            _sender.ReplyError("host:resources", ids, ErrorSanitizer.ForClient(ex));
        }
    }

    private static async Task<HostRow> AskAsync(string key, string label, string kind, bool thisComputer,
        Func<CancellationToken, Task<ISessionBridge>> bridgeOf, bool containers)
    {
        using var cts = new CancellationTokenSource(PerHostBudget);
        try
        {
            var bridge = await bridgeOf(cts.Token).ConfigureAwait(false);
            var outcome = await new ProcessInfoProxy(bridge).HostAsync(containers, cts.Token).ConfigureAwait(false);
            return new HostRow(key, label, kind, thisComputer, outcome.Result, outcome.Error);
        }
        catch (OperationCanceledException)
        {
            return new HostRow(key, label, kind, thisComputer, null, "The host did not answer in time");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[HostResourcesMessageHandler] {key}: {ex.GetType().Name}");
            return new HostRow(key, label, kind, thisComputer, null, "The host could not be asked");
        }
    }

    /// <summary>
    /// The hosts by physical machine. Everything that runs on this computer is one machine, named for it, with
    /// its own row first; on a computer whose figures include its WSL VMs (Windows) that row also carries what
    /// is left after the distros' use. Other hosts are grouped when they report the same host name (a remote
    /// Windows box and its distro, reached separately), else each stands alone.
    /// </summary>
    internal static List<HostMachine> Group(IReadOnlyList<HostRow> rows)
    {
        var machines = new List<HostMachine>();
        var here = rows.Where(r => r.ThisComputer).OrderBy(r => r.Kind == "local" ? 0 : 1).ToList();
        if (here.Count > 0)
        {
            var self = here[0];
            var distros = here.Skip(1).ToList();
            if (self.Reading is { Os: "windows" } win && distros.Count > 0 && distros.All(d => d.Reading is not null))
            {
                double? cpu = win.CpuCores is { } wc && distros.All(d => d.Reading!.CpuCores is not null)
                    ? Math.Max(0, wc - distros.Sum(d => d.Reading!.CpuCores!.Value)) : null;
                long? mem = win.MemUsedMb is { } wm && distros.All(d => d.Reading!.MemUsedMb is not null)
                    ? Math.Max(0, wm - distros.Sum(d => d.Reading!.MemUsedMb!.Value)) : null;
                self = self with { OwnCpuCores = cpu is { } x ? Math.Round(x, 2) : null, OwnMemUsedMb = mem };
            }
            machines.Add(new HostMachine(self.Reading?.Hostname ?? Environment.MachineName.ToLowerInvariant(),
                self.Reading?.LogicalCores, self.Reading?.MemTotalMb, [self, .. distros]));
        }
        foreach (var g in rows.Where(r => !r.ThisComputer).GroupBy(r => r.Reading?.Hostname ?? "\0" + r.Key, StringComparer.OrdinalIgnoreCase))
        {
            var list = g.OrderBy(r => r.Reading?.Wsl is null ? 0 : 1).ToList();
            machines.Add(new HostMachine(list[0].Reading?.Hostname ?? list[0].Label,
                list.Max(r => r.Reading?.LogicalCores), list.Max(r => r.Reading?.MemTotalMb), list));
        }
        return machines;
    }
}
