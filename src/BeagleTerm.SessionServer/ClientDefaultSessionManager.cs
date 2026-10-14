using System.Collections.Concurrent;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The one create path for a client's DEFAULT session manager — the one an <c>sm.exec</c> /
/// <c>ps.*</c> request gets when it names no session, keyed by the client's own id.
///
/// <para>
/// <c>PsRpcHandler</c> and <c>SmRpcHandler</c> each had a copy, and neither had the check
/// <c>sm.connect</c> has (<c>SmRpcHandler.ReleaseIfClientIsGone</c>): building a manager takes
/// seconds, a handler is not cancelled by its client going away, and disconnect cleanup walks the
/// client's managers once. A default manager registered after that walk was owned by a client that
/// no longer existed, was never marked detached, and so was never swept — a runspace leaked for the
/// daemon's lifetime per late request.
/// </para>
/// </summary>
internal static class ClientDefaultSessionManager
{
    public const string ClientGoneMessage = "Client disconnected during session manager initialization";

    /// <exception cref="ObjectDisposedException">
    /// The client's disconnect cleanup began while the manager was being built; nothing was kept.
    /// </exception>
    public static SessionManagerInstance GetOrCreate(
        ConcurrentDictionary<string, SessionManagerInstance> managers,
        ConcurrentDictionary<string, HashSet<string>> clientSessions,
        ServerClient client)
    {
        var id = client.Id;
        if (managers.TryGetValue(id, out var existing))
            return existing;

        var sm = new SessionManagerInstance(id, id);
        if (!managers.TryAdd(id, sm))
        {
            // Another request from this client won the race; use its manager.
            sm.Dispose();
            return managers.TryGetValue(id, out var winner)
                ? winner
                : throw new ObjectDisposedException(ClientGoneMessage);
        }

        var sessions = clientSessions.GetOrAdd(id, _ => new HashSet<string>());
        lock (sessions) { sessions.Add(id); }

        // AFTER the manager is in the client's set: cleanup raises its flag before it reads that
        // set, so whichever of the two runs second sees the other's write. Unlike an sm.connect
        // manager this one is never reattachable — its key is a connection id, which no later
        // connection will ever present — so it is not left detached for the sweep, it is ended.
        if (!client.DisconnectCleanupStarted)
            return sm;

        lock (sessions)
        {
            sessions.Remove(id);
            if (sessions.Count == 0)
                clientSessions.TryRemove(new KeyValuePair<string, HashSet<string>>(id, sessions));
        }
        // By value: cleanup may have won the remove (and disposed it) already.
        if (managers.TryRemove(new KeyValuePair<string, SessionManagerInstance>(id, sm)))
        {
            try { sm.Dispose(); } catch (Exception ex) { RpcErrorScrub.LogFault("default session manager release", ex); }
        }
        ServerLog.Log($"default session manager for {id[..Math.Min(8, id.Length)]} was built after its " +
            "client disconnected; released");
        throw new ObjectDisposedException(ClientGoneMessage);
    }
}
