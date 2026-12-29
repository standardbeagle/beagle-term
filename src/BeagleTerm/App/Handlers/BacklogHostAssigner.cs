using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Gives the items that no host was chosen for to a host. They wait in this computer's backlog; a host never speaks to another, so the
/// window's backend looks at them every <see cref="Every"/>: it asks each connected host whether it would soon get to one
/// (<see cref="BacklogFit.IsFree"/>), and the best of those takes it (<see cref="BacklogFitRule"/>), this computer in place, another one by the
/// same move as "run it on another host". A host takes one a round, since what it said before that is no longer true.
///
/// It holds nothing of its own but which host refused what, and until when: the items and their holds are the daemons', and two windows that
/// give the same item away are two moves of it (statewalk model <c>backlog-rehost</c>).
/// </summary>
internal sealed class BacklogHostAssigner : IDisposable
{
    internal static readonly TimeSpan Every = TimeSpan.FromSeconds(15);
    /// <summary>A host that refused an item is not asked for it again for so long.</summary>
    internal static readonly TimeSpan NotAgainFor = TimeSpan.FromMinutes(5);
    private const int MaxIdChars = 64, MaxAgentChars = 16, MaxProjectKeyChars = 4200;

    private readonly Func<ISessionBridge?> _local;
    private readonly ConnectedHosts _hosts;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _lifetime = new();
    /// <summary>Read and written by the one round that runs.</summary>
    private readonly Dictionary<(string Id, string HostKey), DateTimeOffset> _refused = [];

    /// <param name="local">This computer's session server while it is connected. Nothing is started for this.</param>
    public BacklogHostAssigner(Func<ISessionBridge?> local, SessionManagerBridgeResolver routes, TimeProvider? time = null)
    {
        _local = local;
        _hosts = new ConnectedHosts(_ => local() is { } bridge ? Task.FromResult(bridge) : Task.FromException<ISessionBridge>(new IOException(ConnectedHosts.NotConnected)),
            routes, nameof(BacklogHostAssigner));
        _time = time ?? TimeProvider.System;
    }

    public void Start() => _ = Task.Run(async () =>
    {
        using var timer = new PeriodicTimer(Every, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(_lifetime.Token).ConfigureAwait(false))
            {
                try { await RoundAsync(_lifetime.Token).ConfigureAwait(false); }
                catch (Exception ex) when (!_lifetime.IsCancellationRequested)
                {
                    DiagnosticLog.Log($"[BacklogHostAssigner] round failed: {ex.GetType().Name}");
                }
            }
        }
        catch (OperationCanceledException) { /* the window goes */ }
    });

    /// <summary>One look at the items without a host. Never two at once.</summary>
    internal async Task RoundAsync(CancellationToken ct)
    {
        if (_local() is not { } here) return;
        var said = await BacklogHostMessageHandler.AskAsync(here, "backlog.unassigned", new { }, ct).ConfigureAwait(false);
        // Also when its session server is too old to keep such items.
        if (said.Result is not { } answer || !answer.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return;

        var now = _time.GetUtcNow();
        foreach (var over in _refused.Where(r => r.Value <= now).Select(r => r.Key).ToList()) _refused.Remove(over);
        var busy = new HashSet<string>(StringComparer.Ordinal);
        var fits = new Dictionary<(string Project, string? Agent), IReadOnlyList<HostAnswer<BacklogFit>>>();
        foreach (var item in items.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (Str(item, "id", MaxIdChars) is not { } id || Str(item, "project", MaxProjectKeyChars) is not { } project) continue;
            var agent = Str(item, "agent", MaxAgentChars);
            if (!fits.TryGetValue((project, agent), out var hosts))
                fits[(project, agent)] = hosts = await _hosts.AskAsync(null, (bridge, asked) => new PlanProxy(bridge).FitAsync(project, agent, asked)).ConfigureAwait(false);
            var best = BacklogFitRule.Best(hosts.Where(h => h.Result is { Refusal: null, IsFree: true } && !busy.Contains(h.HostKey) && !_refused.ContainsKey((id, h.HostKey)))
                .Select(h => (h.HostKey, h.Result!)), TransportConfig.LocalConnectionKey);
            if (best is null) continue;
            busy.Add(best);
            var there = best == TransportConfig.LocalConnectionKey ? here : await _hosts.BridgeOfAsync(best, ct).ConfigureAwait(false);
            if (there is null) continue;
            var error = await BacklogHostMessageHandler.GiveAsync(here, there, id, ifUnassigned: true).ConfigureAwait(false) is { Id: null } not ? not.Code ?? "refused" : null;
            // "changed": not the host's refusal, the user was quicker.
            if (error is not null and not "changed") _refused[(id, best)] = now + NotAgainFor;
            DiagnosticLog.Log($"[BacklogHostAssigner] {id} to {best}: {error ?? "taken"}");
        }
    }

    private static string? Str(JsonElement p, string name, int max) => BacklogHostMessageHandler.Str(p, name, max);

    public void Dispose() => _lifetime.Cancel();
}
