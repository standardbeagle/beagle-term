using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>One host's answer to <c>project:summary</c>: its own daemon's summary, or why there is none.</summary>
internal sealed record ProjectSummaryHost(string HostKey, string Label, string Kind, ProjectSummaryResponse? Summary, string? Error,
    bool Unsupported = false);

/// <summary>
/// <c>project:summary {hostKey?, key?}</c>: what each project is doing, asked of every host this window is connected
/// to — this computer's daemon and each WSL/SSH daemon with a live bridge — through <see cref="ProjectSummaryProxy"/>.
/// Each host aggregates its own projects (<c>project.summary</c>); the page merges hosts by the window's project key,
/// the way it merges the project registry. With <c>hostKey</c> only that host is asked (the detail panel names
/// the host whose project it shows); <c>key</c> is that daemon's project key and asks for the detail answer.
/// A host with no live bridge is not connected to; a host that cannot answer says why. Never starts a connect.
/// </summary>
internal sealed class ProjectSummaryMessageHandler : IMessageHandler
{
    internal static readonly TimeSpan PerHostBudget = TimeSpan.FromSeconds(15);
    private const int MaxKeyChars = 4200;

    private readonly MessageSender _sender;
    private readonly Func<CancellationToken, Task<ISessionBridge>> _local;
    private readonly SessionManagerBridgeResolver _routes;

    public ProjectSummaryMessageHandler(MessageSender sender, Func<CancellationToken, Task<ISessionBridge>> localBridge,
        SessionManagerBridgeResolver routes)
    {
        _sender = sender;
        _local = localBridge;
        _routes = routes;
    }

    /// <summary>How this backend declares itself a window to each daemon: the local desktop, or the web host's remote.</summary>
    public WindowDeclaration Window { get; init; } = WindowDeclaration.Local;

    public void Register(Action<string, Func<JsonElement, Task>> register) =>
        register("project:summary", HandleAsync);

    private async Task HandleAsync(JsonElement payload)
    {
        await HandlerYield.OffReadThread();
        var ids = RequestIds.From(payload);
        var onlyHost = Str(payload, "hostKey", 512);
        var key = Str(payload, "key", MaxKeyChars);
        if (key is not null && onlyHost is null)
        {
            _sender.ReplyError("project:summary", ids, "A project's detail names its host");
            return;
        }
        var request = new ProjectSummaryRequest(key, Window: true, Remote: Window.IsRemote ? true : null);
        try
        {
            var asks = new List<Task<ProjectSummaryHost>>();
            if (onlyHost is null or TransportConfig.LocalConnectionKey)
                asks.Add(AskAsync(TransportConfig.LocalConnectionKey, "this computer", "local", ct => _local(ct), request));
            var seen = new HashSet<string>(StringComparer.Ordinal) { TransportConfig.LocalConnectionKey };
            foreach (var id in _routes.AllManagerIds())
            {
                var route = _routes.RouteFor(id);
                // One ask per connection, and only over a bridge that is already up: summarizing must never start a connect.
                if (!route.IsKnown || !route.HasBridgeManager || route.Config.ServedByLocalDaemon) continue;
                if (route.Config.ConnectionKey is not { } hostKey || !seen.Add(hostKey)) continue;
                if (onlyHost is not null && onlyHost != hostKey) continue;
                var bridge = route.Manager.CanReportConnectedBridge ? route.Manager.TryGetConnectedBridge(route.Config) : null;
                if (bridge is null) continue;
                asks.Add(AskAsync(hostKey, route.Config.HostLabel, route.Config.Kind, _ => Task.FromResult(bridge), request));
            }
            var hosts = await Task.WhenAll(asks).ConfigureAwait(false);
            _sender.Reply("project:summary", ids, new Dictionary<string, object?> { ["hosts"] = hosts });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProjectSummaryMessageHandler] project:summary failed: {ex.GetType().Name}");
            _sender.ReplyError("project:summary", ids, ErrorSanitizer.ForClient(ex));
        }
    }

    private static async Task<ProjectSummaryHost> AskAsync(string hostKey, string label, string kind,
        Func<CancellationToken, Task<ISessionBridge>> bridgeOf, ProjectSummaryRequest request)
    {
        using var cts = new CancellationTokenSource(PerHostBudget);
        try
        {
            var bridge = await bridgeOf(cts.Token).ConfigureAwait(false);
            var outcome = await new ProjectSummaryProxy(bridge).SummaryAsync(request, cts.Token).ConfigureAwait(false);
            return new ProjectSummaryHost(hostKey, label, kind, outcome.Result, outcome.Error, outcome.Unsupported);
        }
        catch (OperationCanceledException)
        {
            return new ProjectSummaryHost(hostKey, label, kind, null, "The host did not answer in time");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProjectSummaryMessageHandler] {hostKey}: {ex.GetType().Name}");
            return new ProjectSummaryHost(hostKey, label, kind, null, "The host could not be asked");
        }
    }

    private static string? Str(JsonElement p, string name, int max) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            && v.GetString() is { Length: > 0 } s && s.Length <= max && !s.Contains('\0') ? s : null;
}
