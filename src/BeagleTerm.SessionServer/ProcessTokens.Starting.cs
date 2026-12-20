using System.Collections.Concurrent;

namespace BeagleTerm.SessionServer;

/// <summary>
/// A terminal's token before its terminal is listed. The program has to be started before there is a process to list, so
/// its first instructions can run — and call the daemon — while nothing here answers to its id. Its token is real, so
/// such a call is not refused: it is held until the terminal is listed (or its start has failed), and then answered as
/// any other. The spawn marks both ends (<c>SessionManagerInstance.SpawnProcessAsync</c>, then
/// <see cref="ManagedProcess.AttachAndStartReading"/>, which every spawner calls once the process is indexed, has its
/// pane and its owner), so no spawner has an order of its own to keep.
/// </summary>
internal static partial class ProcessTokens
{
    /// <summary>The most a call is held. Past it the call goes on and is judged by what is listed then.</summary>
    internal static readonly TimeSpan StartWait = TimeSpan.FromSeconds(10);

    private sealed class Start
    {
        public readonly TaskCompletionSource Ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Held;
    }

    private static readonly ConcurrentDictionary<string, Start> s_starting = new(StringComparer.Ordinal);

    /// <summary>The token for a process about to be started: calls made with it are held until <see cref="Started"/> or <see cref="Revoke"/>.</summary>
    internal static string IssueForStart(string processId)
    {
        s_starting.TryAdd(processId, new Start());
        return Issue(processId);
    }

    /// <summary>The process is listed: calls made with its token are answered from now on. A no-op for any other.</summary>
    internal static void Started(string processId)
    {
        if (s_starting.TryRemove(processId, out var start)) start.Ended.TrySetResult();
    }

    /// <summary>Waits while the terminal <paramref name="processId"/> is being started. At once for any other, and for null.</summary>
    internal static async ValueTask WhenStartedAsync(string? processId, CancellationToken ct)
    {
        if (processId is null || !s_starting.TryGetValue(processId, out var start)) return;
        Interlocked.Increment(ref start.Held);
        try { await start.Ended.Task.WaitAsync(StartWait, ct).ConfigureAwait(false); }
        catch (TimeoutException) { ServerLog.Log($"process token: {processId} still not listed after {StartWait.TotalSeconds:0}s; its call goes on"); }
    }

    /// <summary>Test seam: how many calls have been held for a process that is being started.</summary>
    internal static int HeldForTest(string processId) => s_starting.TryGetValue(processId, out var start) ? Volatile.Read(ref start.Held) : 0;
}
