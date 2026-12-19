using System.Collections.Concurrent;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The <c>process.*</c> half of the ACP client terminal (<see cref="AcpTerminalHost"/>): an agent's
/// <c>terminal/create</c> becomes an ordinary PTY process of this daemon — indexed, attachable with
/// <c>process.attach</c>, painted from its screen on reattach, alive across a GUI reload — that is
/// shown inside its chat and never placed alone (it is listed with the command terminals, which the
/// Unplaced list and a live upgrade's handover leave out, as they leave out a command's own terminal).
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>processId -> what to tell when an agent terminal ends: its exit code (null when unknown) and the process.</summary>
    private readonly ConcurrentDictionary<string, Action<int?, ManagedProcess?>> _agentTerminalExits = new(StringComparer.Ordinal);

    /// <summary>
    /// The session manager an agent terminal runs under: the chat's own when it is still live, else any
    /// live one of this daemon (a terminal runs as the daemon's user wherever it starts, as "New
    /// terminal here" does). Null when this daemon has none.
    /// </summary>
    internal SessionManagerInstance? SessionManagerForAgentTerminal(string? preferred)
        => preferred is not null && _sessionManagers.TryGetValue(preferred, out var own) ? own
            : _sessionManagers.Values.OrderBy(m => m.Id, StringComparer.Ordinal).FirstOrDefault();

    /// <summary>Test seam: the spawn itself (program, args, cwd, env) instead of a session manager's.</summary>
    internal Func<string, string[], string, IReadOnlyDictionary<string, string>, CancellationToken, Task<ManagedProcess>>? SpawnAgentTerminalOverride { get; set; }

    /// <summary>
    /// Starts an agent terminal: unheld (the chat's block attaches it), its output observed from the
    /// first byte, and <paramref name="onExit"/> called once when it ends — by exit, or by the backstop
    /// for a process disposed without one (code null).
    /// </summary>
    internal async Task<ManagedProcess> SpawnAgentTerminalAsync(SessionManagerInstance? sm, string program, string[] args,
        string cwd, IReadOnlyDictionary<string, string> env, PtyOutputPump.StoredChunkSink observer,
        Action<int?, ManagedProcess?> onExit, CancellationToken ct)
    {
        ManagedProcess managed;
        if (SpawnAgentTerminalOverride is { } fake) managed = await fake(program, args, cwd, env, ct).ConfigureAwait(false);
        else if (sm is null) throw new InvalidOperationException("No session manager to start the terminal in");
        else managed = await sm.SpawnProcessAsync(program, args, 120, 30, OnProcessExited, ct, usePty: true,
            cwdOverride: cwd, extraEnv: env).ConfigureAwait(false);

        managed.LaunchCwd = cwd;
        _commandTerminals[managed.Id] = 0;
        // Before the read loop starts: the exit is reported only once reading has begun.
        _agentTerminalExits[managed.Id] = onExit;
        _processIndex.TryAdd(managed.Id, managed);
        WireIndexed(managed);
        managed.ObserveOutput(observer);
        ServerLog.Log($"acp terminal: process.spawn id={managed.Id} sm={managed.Model.SessionManagerId} command={program} cwd={cwd}");
        managed.AttachAndStartReading(null);
        NudgeActivity();
        return managed;
    }

    /// <summary>Ends an agent terminal's command for certain (polite, then hard); null when it is not live.</summary>
    internal async Task<PtyTermination.Outcome?> EndAgentTerminalAsync(string processId)
    {
        if (!TryGetLiveProcess(processId, out var managed)) return null;
        Checks?.OnCancelRequested(processId);
        return await managed.TerminateAsync().ConfigureAwait(false);
    }

    /// <summary>The end of a live agent terminal's screen as text; null when it is not live.</summary>
    internal string? AgentTerminalScreen(string processId, int maxLines, int maxChars) =>
        TryGetLiveProcess(processId, out var managed) ? managed.Pump.TryScreenTail(maxLines, maxChars) : null;

    /// <summary>The exit half: called from <see cref="OnProcessExited"/> (with its code) and the backstop (without).</summary>
    private void ReportAgentTerminalExit(string processId, int? exitCode, ManagedProcess? exiting)
    {
        if (!_agentTerminalExits.TryRemove(processId, out var sink)) return;
        try { sink(exitCode, exiting); }
        catch (Exception ex) { ServerLog.Log($"acp terminal: exit of {processId} not reported: {ex.GetType().Name}"); }
    }
}
