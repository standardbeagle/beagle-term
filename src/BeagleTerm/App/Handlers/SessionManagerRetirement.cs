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

    private static string Short(string id) => id[..Math.Min(8, id.Length)];
}
