using BeagleTerm.Sessions;
using BeagleTerm.SessionServer.LiveUpgrade;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The session-manager half of a live upgrade (docs/design/live-upgrade.md §4): a manager that
/// owned a handed-over terminal is rebuilt under the same id and index key, so a reconnecting
/// GUI's <c>sm.connect</c> reattaches it and <c>sm.stop</c> still finds its terminals. The runspace
/// is new — PowerShell state cannot cross a process — and its console timeline is seeded from the
/// transcript exactly as after a restart. A session on another computer waits until a window signs in again
/// (<see cref="PsRemoteChannel.IsWaiting"/>).
/// </summary>
internal sealed partial class SmRpcHandler
{
    /// <summary>The client id a rebuilt manager is published under, then released from: it is detached.</summary>
    internal const string HandoverClientId = "live-upgrade";

    /// <summary>
    /// Rebuilds <paramref name="handed"/> and gives it <paramref name="processes"/>. Under the index key's
    /// lock, so a GUI reconnecting under the same key waits for it instead of building a second
    /// manager. Returns the manager, or null when it could not be built — the processes then stay in
    /// the daemon's index, still listed, attached and killed by id; only <c>sm.stop</c> cannot name them.
    /// </summary>
    internal async Task<SessionManagerInstance?> RebuildForHandoverAsync(HandedManager handed,
        IReadOnlyList<ManagedProcess> processes, CancellationToken ct)
    {
        var kind = Enum.TryParse<ConnectionKind>(handed.ConnectionKind, ignoreCase: true, out var k) ? k : ConnectionKind.Local;
        var lockKey = handed.IndexKey ?? "id:" + handed.Id;
        using var keyLock = await _registry.EnterKeyLockAsync(lockKey, ct).ConfigureAwait(false);

        // A client got here first under the same key (it cannot have, before the endpoint was bound,
        // but the rule is the connect's): that manager takes the processes.
        if (handed.IndexKey is { } key && _registry.TryGetIndexed(key, out var existing) || _registry.TryGet(handed.Id, out existing))
        {
            foreach (var p in processes) existing!.AdoptHandedOver(p);
            return existing;
        }

        SessionManagerInstance sm;
        try
        {
            if (kind == ConnectionKind.PsRemote)
            {
                if (WaitingSessionOf(handed) is not { } waiting) return null;
                sm = waiting;
            }
            else if (kind == ConnectionKind.Mosh)
            {
                // Its terminals ended with the earlier server; the session itself is only an address.
                if (MoshSessionOf(handed.Id, HandoverClientId, handed.ConnectionUri) is not { } mosh) return null;
                sm = mosh;
            }
            else
                sm = await Builds.BuildAsync(() => new SessionManagerInstance(handed.Id, HandoverClientId, kind, handed.ConnectionUri), ct)
                    .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            ServerLog.Log($"live-upgrade: rebuilding session manager {handed.Id[..Math.Min(8, handed.Id.Length)]} failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }

        try
        {
            if (!kind.IsOnAnotherComputer() && handed.Cwd is { Length: > 0 } cwd && Directory.Exists(cwd)) sm.SyncCwdFromClient(cwd);
        }
        catch (Exception ex) { ServerLog.Log($"live-upgrade: restoring a rebuilt manager's cwd failed: {ex.GetType().Name}"); }

        sm.IndexKey = handed.IndexKey;
        if (_transcripts is { } transcripts && handed.IndexKey is { } indexKey)
        {
            try
            {
                await sm.Console.BindPersistenceAsync(transcripts, indexKey, new TranscriptHeader
                {
                    Command = kind.ToString(),
                    Cwd = sm.Cwd,
                    DaemonInstanceId = SessionServer.InstanceId,
                }, ct).ConfigureAwait(false);
                sm.Transcripts = transcripts;
            }
            catch (Exception ex) { ServerLog.Log($"live-upgrade: a rebuilt manager's timeline was not seeded: {ex.GetType().Name}"); }
        }

        var published = handed.IndexKey is { } ik
            ? _registry.TryPublish(sm, ik, HandoverClientId)
            : _registry.TryAddUnindexed(sm);
        if (!published)
        {
            try { sm.Dispose(); } catch { /* nothing of its own yet */ }
            return null;
        }
        // Detached, exactly as a manager whose client went away: the next sm.connect under its key
        // reattaches it, and the sweep keeps it while it has live work.
        sm.MarkDisconnectedIf(HandoverClientId);
        if (handed.WindowHeld) sm.KeepForWindow();
        _registry.RemoveFromClient(HandoverClientId, sm.Id);
        foreach (var p in processes) sm.AdoptHandedOver(p);
        ServerLog.Log($"live-upgrade: rebuilt session manager {sm.Id[..Math.Min(8, sm.Id.Length)]} with {processes.Count} terminal(s)");
        return sm;
    }
}
