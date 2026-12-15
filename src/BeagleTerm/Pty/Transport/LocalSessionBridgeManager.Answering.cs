using System.Diagnostics;
using BeagleTerm.App;
using BeagleTerm.Utilities;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// A local session server that is there and does not answer. Nothing ends on its own then: the socket stays open, so no
/// loss is reported, no reconnect runs, and every terminal and command in the window simply stops, with nothing said.
/// The remote managers read that silence as a dead connection and replace it; here it is only SAID, with
/// <see cref="RestartNotAnsweringAsync"/> for the user to press. A machine that is swapping looks the same as a hang,
/// and a restart ends the PowerShell sessions and agents the server holds.
/// </summary>
public sealed partial class LocalSessionBridgeManager
{
    /// <summary>How long between questions, how long one may take, and how many in a row go unanswered before it is said: 30 s.</summary>
    internal static readonly TimeSpan AskEvery = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(5);
    internal const int MissesUntilSaid = 3;

    /// <summary>The server that is not answering, or null. Its process id is null when it never said which it was.</summary>
    internal sealed record Silent(int? Pid);

    private Silent? _silent;

    internal Silent? NotAnswering => Volatile.Read(ref _silent);

    /// <summary>Raised when <see cref="NotAnswering"/> changes: once when it is said, once when it is over.</summary>
    internal event EventHandler<Silent?>? NotAnsweringChanged;

    /// <summary>Ends one process, never its tree (the PTY host and its terminals are in it). Returns why not, or null. Test seam.</summary>
    internal Func<int?, string?> EndServer { get; set; } = EndServerProcess;

    private void SetNotAnswering(Silent? now)
    {
        var before = Interlocked.Exchange(ref _silent, now);
        if (before == now) return;
        Log(now is null
            ? "[LocalSessionBridgeManager] The local session server answers again (or is gone)"
            : $"[LocalSessionBridgeManager] The local session server (pid {now.Pid?.ToString() ?? "unknown"}) is not answering; offering to restart it");
        try { NotAnsweringChanged?.Invoke(this, now); }
        catch (Exception ex) { Log($"[LocalSessionBridgeManager] NotAnsweringChanged handler failed: {ex.Message}"); }
    }

    /// <summary>
    /// Asks a published bridge's server whether it is there, for as long as it is the published one. Counted in
    /// unanswered questions, not in time since the last answer: a computer that slept for a night would otherwise wake to
    /// a server eight hours silent.
    /// </summary>
    private async Task WatchAnsweringAsync(ISessionBridge bridge, CancellationToken ct)
    {
        var misses = 0;
        try
        {
            while (ReferenceEquals(Volatile.Read(ref _bridge), bridge))
            {
                await Task.Delay(AskEvery, Clock, ct).ConfigureAwait(false);
                if (!ReferenceEquals(Volatile.Read(ref _bridge), bridge)) return;
                if (await AnswersAsync(bridge, ct).ConfigureAwait(false))
                {
                    misses = 0;
                    if (ReferenceEquals(Volatile.Read(ref _bridge), bridge)) SetNotAnswering(null);
                    continue;
                }
                if (++misses == MissesUntilSaid && ReferenceEquals(Volatile.Read(ref _bridge), bridge))
                    SetNotAnswering(new Silent((bridge as LocalSessionBridge)?.DaemonPid));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log($"[LocalSessionBridgeManager] Watching the local session server ended: {ex.GetType().Name}: {ex.Message}"); }
    }

    private async Task<bool> AnswersAsync(ISessionBridge bridge, CancellationToken ct)
    {
        using var within = new CancellationTokenSource(AnswerWithin, Clock);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, within.Token);
        try
        {
            // Any answer is an answer, an error too: it is there.
            _ = await bridge.SendRequestAsync("health", null, either.Token).WaitAsync(either.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is not OperationCanceledException) { return false; }
    }

    /// <summary>
    /// "Restart it": ends the server that is not answering, which drops the bridge, and the ordinary reconnect starts
    /// another. On Windows its terminals are taken over by that one (live-upgrade.md §10.7). Does nothing to a server that
    /// answers again by the time the button is pressed. Returns whether it was ended and what to say.
    /// </summary>
    internal async Task<(bool Restarted, string? Message)> RestartNotAnsweringAsync(CancellationToken ct)
    {
        if (NotAnswering is not { } silent) return (false, "It is answering again.");
        if (Volatile.Read(ref _bridge) is { } bridge && await AnswersAsync(bridge, ct).ConfigureAwait(false))
        {
            SetNotAnswering(null);
            return (false, "It is answering again.");
        }
        if (await Task.Run(() => EndServer(silent.Pid), ct).ConfigureAwait(false) is { } why) return (false, why);
        Log($"[LocalSessionBridgeManager] Ended the local session server (pid {silent.Pid?.ToString() ?? "unknown"}) at the user's request: it was not answering");
        ForgetLosses(); // asked for, not one more crash
        SetNotAnswering(null);
        // With a bridge its end starts the reconnect; a window that never got one starts it here.
        if (!IsAvailable) TriggerReconnect(LocalKey);
        return (true, null);
    }

    /// <summary>
    /// Ends the process discovery names, and only if it is the one that stopped answering and still the process that was
    /// recorded (its start time): a pid alone can be another program's by now.
    /// </summary>
    private static string? EndServerProcess(int? pid)
    {
        const string ByHand = "BeagleTerm could not end it. Sign out of Windows and in again to restart it.";
        if (LocalServerDiscovery.ReadLive() is not { StartTimeUtcTicks: not null } endpoint || pid is { } expected && endpoint.Pid != expected)
            return ByHand;
        try
        {
            using var process = Process.GetProcessById(endpoint.Pid);
            if (!LocalServerDiscovery.IsAlive(endpoint)) return null;
            process.Kill(); // never entireProcessTree: the PTY host is this process's child
            return process.WaitForExit(5000) ? null : ByHand;
        }
        catch (ArgumentException) { return null; } // gone by itself
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            DiagnosticLog.Log($"[LocalSessionBridgeManager] Ending the local session server failed: {ex.GetType().Name}: {ex.Message}");
            return ByHand;
        }
    }
}
