using System.Text.Json;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The one rule for ending a session manager: <b>a stop ends the processes its caller names, never
/// one it does not.</b> Every caller that stops a manager — <c>sm.stop</c> by key or id,
/// <c>sm.disconnect</c> — asks this, and no client re-decides it.
///
/// <para>
/// A manager is not one terminal. A tmux pane runs in the session of the pane that split it, a
/// terminal docked from an inline block runs in its PowerShell tab's session, and a terminal moved
/// to another desktop keeps the session it was born in. So the processes in one manager can be
/// shown on several desktops, in several windows, and only the daemon sees all of them. Disposing
/// a manager kills everything in it: shutting down a desktop of tmux panes took every other
/// terminal in the leader's session with it — a whole desktop of agents, gone in one
/// <c>sm.stop</c>. The GUI had a copy of a "last user" guard for one of its kill paths
/// (<c>isLastUserOfSessionManager</c>); the shutdown path had none, and no copy could see a
/// process another window shows.
/// </para>
///
/// <para>
/// The caller says what it is ending: <c>processIds</c> (the daemon process ids it shows), or
/// <c>allProcesses: true</c> when the manager is wholly its own (a per-tile session, a backend
/// reset). A live process it did not name is kept; the named ones are stopped; and the manager
/// stays up for the kept ones, marked <see cref="SessionManagerInstance.ReleaseWhenIdle"/> so the
/// sweep ends it once they are gone. The reply says so (<c>retained</c>, <c>keptProcessIds</c>).
/// A caller that names nothing ends nothing it cannot see: an older client is safe by default.
/// </para>
/// </summary>
internal static class SessionManagerStopRule
{
    /// <summary>
    /// Applies the rule to <paramref name="sm"/>. Returns the ids of the live processes that were
    /// kept — empty when the manager may be stopped whole, which the caller then does.
    /// </summary>
    public static async Task<IReadOnlyList<string>> StopNamedKeepRestAsync(
        SessionManagerInstance sm, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.GetParam("allProcesses") is { ValueKind: JsonValueKind.True }) return [];

        var named = new HashSet<string>(StringComparer.Ordinal);
        if (request.GetParam("processIds") is { ValueKind: JsonValueKind.Array } ids)
            foreach (var id in ids.EnumerateArray())
                if (id.ValueKind == JsonValueKind.String && id.GetString() is { Length: > 0 and <= 512 } s)
                    named.Add(s);

        var live = sm.GetAllProcesses().Where(p => p.Model.State != ProcessModelState.Exited).ToList();
        var kept = live.Where(p => !named.Contains(p.Model.Id)).Select(p => p.Model.Id).ToList();
        if (kept.Count == 0) return [];

        // Mark before stopping: a sweep landing between the stops and the mark must not find an
        // unmarked keyed shell and keep it forever, nor a marked one with the named still running.
        sm.ReleaseWhenIdle = true;
        foreach (var process in live.Where(p => named.Contains(p.Model.Id)))
        {
            await process.StopAsync(ct);
            await process.DeleteTranscriptAsync(ct);
        }
        ServerLog.Log($"sm stop: kept session manager {sm.Id[..Math.Min(8, sm.Id.Length)]} for " +
            $"{kept.Count} process(es) the caller did not name; released once they exit");
        return kept;
    }
}
