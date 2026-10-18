using System.Collections.Concurrent;

namespace BeagleTerm.SessionServer;

/// <summary>
/// A PTY holder that the exited-PTY sweep may reclaim once its exit is final. Both id-spaces
/// implement it — <see cref="ManagedSession"/> (<c>session.*</c>) and <see cref="ManagedProcess"/>
/// (<c>process.*</c>, PTY and pipes alike) — each stating in
/// <see cref="ExitFinalisedAt"/> what "final" means for it, because their exit bookkeeping differs.
/// </summary>
internal interface IExitedPtyHolder : IDisposable
{
    /// <summary>
    /// When the exit became final — the moment from which the retention window runs — or null
    /// while the child is still alive in ANY form (running, detached, backgrounded) or its exit
    /// is not yet settled. Null is never reaped: detached-but-running is exactly what detach
    /// exists to keep alive ("ownership is not lifetime").
    /// </summary>
    DateTime? ExitFinalisedAt { get; }
}

/// <summary>
/// The one retention rule for exited PTYs, in both id-spaces: an exited holder is KEPT for the
/// TTL, so a GUI that was away when it exited still learns the exit code when it reattaches
/// (<c>session.list</c> / <c>session.attach</c>, <c>Reconcile</c>), and only then disposed —
/// which is what releases the PTY master fd and the screen and ring it held.
///
/// <para>
/// This was written twice — <c>SessionManagerInstance.ReapExitedProcesses</c> and
/// <c>SessionRpcHandler.ReapExitedSessions</c> — as the same loop over two maps, differing only in
/// how each type spells "exited" and in whether the caller unhooks a handler. The id-space entry
/// points remain (each owns its map and its own guards, such as a stopping manager's), and both
/// now run this.
/// </para>
/// </summary>
internal static class ExitedPtyRetention
{
    /// <summary>
    /// Removes and disposes every holder in <paramref name="holders"/> whose exit became final
    /// before <paramref name="cutoff"/>. Returns how many were reaped.
    /// </summary>
    /// <param name="onRemoved">
    /// Runs after a holder has been won from the map and before it is disposed (a caller unhooks
    /// its exit handler there).
    /// </param>
    internal static int Reap<T>(
        ConcurrentDictionary<string, T> holders, DateTime cutoff, Action<T>? onRemoved = null)
        where T : class, IExitedPtyHolder
    {
        var reaped = 0;
        foreach (var (id, holder) in holders)
        {
            if (holder.ExitFinalisedAt is not { } exitedAt || exitedAt >= cutoff) continue;

            // Remove first: only the winner of the race disposes, so a concurrent sweep, a close
            // or a shutdown can't double-dispose the PTY connection.
            if (!holders.TryRemove(id, out var dead)) continue;

            onRemoved?.Invoke(dead);
            try { dead.Dispose(); } catch { /* best effort — the fd is going away regardless */ }
            reaped++;
        }
        return reaped;
    }
}
