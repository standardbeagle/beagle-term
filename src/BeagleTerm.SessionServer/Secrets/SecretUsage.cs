using System.Collections.Concurrent;

namespace BeagleTerm.SessionServer.Secrets;

/// <summary>
/// Which running processes on this daemon were started with which secrets (SPEC §5.5, §8.2) —
/// names only. A process keeps the environment it started with, so after a rotation or a revoke the
/// user needs to know what still holds the old value; this is that list, and the key badge on a
/// terminal tile reads the same names.
/// </summary>
/// <remarks>
/// Recorded when a PTY or pipes process is constructed (<see cref="ManagedProcess"/>,
/// <see cref="ManagedSession"/>), from the same lease cache <see cref="PtyEnvironment.Build"/> injected
/// from a moment earlier, and forgotten when the process exits or is disposed.
/// </remarks>
internal sealed class SecretUsage
{
    /// <summary>The daemon's own registry; tests use a private one.</summary>
    public static SecretUsage Process { get; } = new();

    internal sealed record Use(string ProcessId, IReadOnlyList<string> Names, DateTimeOffset StartedAt);

    private readonly ConcurrentDictionary<string, Use> _uses = new(StringComparer.Ordinal);

    /// <summary>Records <paramref name="names"/> for a process. Nothing is recorded for none.</summary>
    public void Track(string processId, IReadOnlyList<string> names, DateTimeOffset startedAt)
    {
        if (names.Count == 0) return;
        _uses[processId] = new Use(processId, names, startedAt);
    }

    public void Forget(string processId) => _uses.TryRemove(processId, out _);

    /// <summary>The names a process started with (empty when none, or not known here).</summary>
    public IReadOnlyList<string> NamesFor(string processId) =>
        _uses.TryGetValue(processId, out var use) ? use.Names : [];

    /// <summary>Every recorded process, by secret name.</summary>
    public IReadOnlyDictionary<string, List<Use>> BySecret()
    {
        var result = new Dictionary<string, List<Use>>(StringComparer.Ordinal);
        foreach (var use in _uses.Values)
            foreach (var name in use.Names)
            {
                if (!result.TryGetValue(name, out var list)) result[name] = list = [];
                list.Add(use);
            }
        return result;
    }

    /// <summary>
    /// The secret names a process started now gets: the `auto` leases this daemon holds, the same set
    /// <see cref="PtyEnvironment.Build"/> injects (a variable the session overrides is still counted:
    /// the process was started while the secret was here).
    /// </summary>
    public static IReadOnlyList<string> AutoNamesNow(SecretLeaseCache? cache = null) =>
        (cache ?? SecretLeaseCache.Process).Snapshot()
            .Where(l => l.Delivery == SecretDelivery.Auto)
            .Select(l => l.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
}
