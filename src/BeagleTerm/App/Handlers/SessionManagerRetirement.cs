using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Retiring a session-manager id: the ONE way the GUI backend lets go of a manager it no longer
/// reaches. <see cref="SessionTransportRegistry.Unregister"/> is the act, and everything keyed by a
/// session-manager id outside the registry hangs its cleanup on
/// <see cref="SessionTransportRegistry.Unregistered"/> (the bridge session context, notification
/// routing, port-forward watchers).
///
/// <para>
/// Until this existed the only retirement was <c>sm:disconnect</c>. A desktop shutdown stopped the
/// managers through <c>sm.stop</c> and left their ids registered, and a reconnect after a remote
/// daemon restart minted a new id and never retired the old one — each left a registry entry and a
/// <c>BridgeSessionContext</c> (with its bridge subscriptions) for the life of the window.
/// </para>
///
/// <para>
/// A retirement must be PROVEN, never inferred from a client going away: ownership is not lifetime,
/// and a remote manager is shared by every tile on its host. The proof is the daemon's own answer —
/// <c>sm.reconcile</c> says <c>known: false</c> for a manager it does not hold. Anything else (an
/// error, a timeout, an unreachable bridge, a shape we do not recognise) proves nothing, and the id
/// stays registered.
/// </para>
/// </summary>
internal static class SessionManagerRetirement
{
    /// <summary>How long one proof-of-absence probe may take before it is treated as "unknown".</summary>
    internal static readonly TimeSpan ProbeBudget = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Asks the daemon behind <paramref name="bridge"/> whether it holds
    /// <paramref name="sessionManagerId"/>, and retires the id when it answers that it does not.
    /// Never throws; true only when the id was retired.
    /// </summary>
    public static async Task<bool> RetireIfGoneAsync(SessionTransportRegistry registry, ISessionBridge bridge,
        string sessionManagerId, CancellationToken ct = default)
    {
        if (!registry.TryGet(sessionManagerId, out _)) return false;
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(ProbeBudget);
            var response = await bridge.SendRequestAsync("sm.reconcile",
                new { sessionManagerId }, budget.Token).ConfigureAwait(false);
            if (!ProvesAbsent(response))
            {
                // Held: by the daemon that answers now, which after a live upgrade is not the one it was connected under.
                if (HeldBy(response) is { } daemon) registry.Restamp(sessionManagerId, daemon);
                return false;
            }
            // "Not held" is not "gone" while terminals still run under the id. A live upgrade whose donor
            // carried no manager for them (an older donor, or a second hop before the first one's rebuild)
            // leaves an adopter holding live terminals that name a manager it never rebuilt. Retiring the id
            // then refused every keystroke for them, although the daemon types into them by process id.
            if (await OrphanedTerminalsUnderAsync(bridge, sessionManagerId, budget.Token).ConfigureAwait(false) is not 0 and var live)
            {
                DiagnosticLog.Log($"[SessionManagerRetirement] keeping {Short(sessionManagerId)}: the daemon does not hold it, "
                    + (live is { } n ? $"but {n} terminal(s) still run under it" : "and could not say whether terminals still run under it"));
                if (DaemonOf(response) is { } answering) registry.Restamp(sessionManagerId, answering);
                return false;
            }
            DiagnosticLog.Log($"[SessionManagerRetirement] retiring {Short(sessionManagerId)}: the daemon does not hold it");
            registry.Unregister(sessionManagerId);
            return true;
        }
        catch (Exception ex)
        {
            // Unknown is not gone. Keep the id; a later shutdown, reconnect or disconnect retires it.
            DiagnosticLog.Log($"[SessionManagerRetirement] could not verify {Short(sessionManagerId)}: {ex.GetType().Name}");
            return false;
        }
    }

    /// <summary>
    /// Makes every retirement take the id's bridge session context with it, plus whatever
    /// <paramref name="alsoRetire"/> keys by the id (agent routes). Before this, only the registry
    /// entry went: nothing ever disposed the context, so each retired manager left a
    /// <c>BridgeSessionContext</c> and its bridge subscriptions for the life of the window.
    /// Dispose the result to stop following (the registry outlives a GUI reconnect's router).
    /// </summary>
    public static IDisposable FollowRegistry(SessionTransportRegistry registry, BeagleTerm.PowerShell.SessionContextManager contexts,
        Action<string>? alsoRetire = null)
    {
        var tracker = new EventSubscriptionTracker(msg => DiagnosticLog.Log(msg));
        Action<string, TransportConfig> onRetired = (sessionManagerId, _) =>
        {
            try
            {
                contexts.UnregisterSession(sessionManagerId);
                alsoRetire?.Invoke(sessionManagerId);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Log($"[SessionManagerRetirement] retiring {Short(sessionManagerId)} failed: {ex.GetType().Name}");
            }
        };
        tracker.Track(
            () => registry.Unregistered += onRetired,
            () => registry.Unregistered -= onRetired);
        return tracker;
    }

    /// <summary>True only for a successful <c>sm.reconcile</c> reply that says <c>known: false</c>.</summary>
    internal static bool ProvesAbsent(JsonRpcResponse response)
        => !response.IsError
           && response.Result is { ValueKind: JsonValueKind.Object } result
           && result.TryGetProperty("known", out var known)
           && known.ValueKind == JsonValueKind.False;

    /// <summary>The daemon instance of a successful <c>sm.reconcile</c> reply that says <c>known: true</c>, else null.</summary>
    internal static string? HeldBy(JsonRpcResponse response)
    {
        if (response.IsError || response.Result is not { ValueKind: JsonValueKind.Object } result
            || !result.TryGetProperty("known", out var known) || known.ValueKind != JsonValueKind.True)
            return null;
        DaemonLineage.Shared.NoteFrom(result);
        return result.TryGetProperty("daemonInstanceId", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
    }

    /// <summary>
    /// How many live terminals the daemon behind <paramref name="bridge"/> runs under
    /// <paramref name="sessionManagerId"/>, from <c>process.listActivity</c> (every live process across
    /// managers, with the manager each names). 0 when it answers with none, or is a daemon without the
    /// method (nothing can be learnt there, and retiring is what it always did); null when the answer
    /// proves nothing (an error, a timeout, a shape we do not recognise) — unknown is not "none".
    /// </summary>
    internal static async Task<int?> OrphanedTerminalsUnderAsync(ISessionBridge bridge, string sessionManagerId,
        CancellationToken ct)
    {
        try
        {
            var response = await bridge.SendRequestAsync("process.listActivity", new { }, ct).ConfigureAwait(false);
            if (response.IsError) return response.Error?.Code == JsonRpcProtocol.MethodNotFound ? 0 : null;
            var live = LiveProcessManagers(response);
            return live is null ? null : live.Values.Count(m => string.Equals(m, sessionManagerId, StringComparison.Ordinal));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[SessionManagerRetirement] could not list terminals under {Short(sessionManagerId)}: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>
    /// processId → the session manager it names, for every live process a <c>process.listActivity</c>
    /// reply lists; null when the reply is not one.
    /// </summary>
    internal static Dictionary<string, string?>? LiveProcessManagers(JsonRpcResponse response)
    {
        if (response.IsError || response.Result is not { ValueKind: JsonValueKind.Object } result
            || !result.TryGetProperty("processes", out var processes) || processes.ValueKind != JsonValueKind.Array)
            return null;
        var map = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var p in processes.EnumerateArray())
        {
            if (p.ValueKind != JsonValueKind.Object
                || !p.TryGetProperty("processId", out var idEl) || idEl.ValueKind != JsonValueKind.String
                || idEl.GetString() is not { Length: > 0 } id) continue;
            map[id] = p.TryGetProperty("sessionManagerId", out var smEl) && smEl.ValueKind == JsonValueKind.String
                ? smEl.GetString() : null;
        }
        return map;
    }

    /// <summary>
    /// Of <paramref name="processIds"/>, the ones the daemon behind <paramref name="bridge"/> runs live
    /// under a session manager it proves it does not hold (<c>sm.reconcile</c> says <c>known: false</c>):
    /// terminals a live upgrade handed over without their manager. A restore that verifies them against
    /// their owner's current manager does not find them in its list, and read them as casualties of a
    /// restart while they ran. Empty on any answer that proves nothing; never throws.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> FindOrphanedAsync(ISessionBridge bridge,
        IReadOnlyCollection<string> processIds, CancellationToken ct = default)
    {
        if (processIds.Count == 0) return [];
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(ProbeBudget);
            var live = LiveProcessManagers(await bridge.SendRequestAsync("process.listActivity", new { }, budget.Token)
                .ConfigureAwait(false));
            if (live is null) return [];
            var candidates = processIds.Distinct(StringComparer.Ordinal)
                .Where(id => live.TryGetValue(id, out var sm) && !string.IsNullOrEmpty(sm))
                .ToList();
            var absent = new Dictionary<string, bool>(StringComparer.Ordinal);
            var orphaned = new List<string>();
            foreach (var id in candidates)
            {
                var sm = live[id]!;
                if (!absent.TryGetValue(sm, out var gone))
                {
                    var reply = await bridge.SendRequestAsync("sm.reconcile", new { sessionManagerId = sm }, budget.Token)
                        .ConfigureAwait(false);
                    absent[sm] = gone = ProvesAbsent(reply);
                }
                if (gone) orphaned.Add(id);
            }
            if (orphaned.Count > 0)
                DiagnosticLog.Log($"[SessionManagerRetirement] {orphaned.Count} recorded terminal(s) run under a manager the daemon does not hold: counted alive");
            return orphaned;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[SessionManagerRetirement] could not look for orphaned terminals: {ex.GetType().Name}");
            return [];
        }
    }

    private static string? DaemonOf(JsonRpcResponse response)
        => response.Result is { ValueKind: JsonValueKind.Object } r
           && r.TryGetProperty("daemonInstanceId", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;

    private static string Short(string id) => id[..Math.Min(8, id.Length)];
}
