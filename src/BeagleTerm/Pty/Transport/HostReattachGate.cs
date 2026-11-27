using System.Collections.Concurrent;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Admits a few automatic terminal re-attaches per host at a time.
///
/// After a host's bridge comes back, every <see cref="WorkspacePtyTransport"/> on it re-attaches
/// from the same <c>BridgeReconnected</c>. Each <c>session.attach</c> makes the daemon serialize
/// that terminal's current screen; a host with a dozen terminals was asked for all of them in one
/// instant, right as it was reached again, and everything else on the link (the frontend's own
/// re-verify, the first command typed) queued behind that burst. A per-host gate keeps the work
/// the same and spreads it out. Hosts never wait on each other.
/// </summary>
internal static class HostReattachGate
{
    /// <summary>Re-attaches in flight per host.</summary>
    public const int PerHost = 3;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.Ordinal);

    /// <summary>
    /// Waits for a turn on <paramref name="connectionKey"/>'s gate. Dispose the result to give the
    /// turn back. A null or empty key has no host to share and is admitted at once.
    /// </summary>
    public static async Task<IDisposable> EnterAsync(string? connectionKey, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(connectionKey)) return Turn.None;
        var gate = Gates.GetOrAdd(connectionKey, _ => new SemaphoreSlim(PerHost, PerHost));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        return new Turn(gate);
    }

    private sealed class Turn(SemaphoreSlim? gate) : IDisposable
    {
        public static readonly Turn None = new(null);
        private SemaphoreSlim? _gate = gate;

        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }
}
