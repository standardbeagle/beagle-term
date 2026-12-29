using System.Collections.Concurrent;
using BeagleTerm.Acp;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The daemon's <see cref="IAcpTerminalHost"/>: an <c>/acp</c> agent's <c>terminal/create</c> runs as a
/// PTY process of this daemon, on the chat's host and in the agent's directory, which the chat shows as
/// a live terminal block (the inline-PTY renderer, attached by <c>process.attach</c>).
///
/// <para>
/// <b>Ownership is not lifetime.</b> The terminal belongs to the CHAT, not to the client that shows it:
/// it is spawned unheld, a client's attach makes it the holder, and a client's disconnect only releases
/// it — exactly as for every other PTY. What ends it is the spec's lifetime: <c>terminal/kill</c> ends the
/// command and keeps the terminal readable; <c>terminal/release</c> ends a command still running and
/// forgets the id; a chat whose agent exits or which the user closes releases what its agent left.
/// The user's Stop on the block is a <c>terminal/kill</c>, so the agent still reads the output and the
/// exit status it is waiting for.
/// </para>
/// <para>
/// The chat hears each terminal start and end (<c>acp.terminal</c>), journaled with the rest of its
/// transcript: a reattach replays it, so a block whose terminal exited — or was released — while no
/// window was looking still shows how it ended, from the last screen sent with the exit.
/// </para>
/// </summary>
internal sealed class AcpTerminalHost : IAcpTerminalHost
{
    /// <summary>The most terminals one chat holds unreleased (running or exited); the agent must release to start more.</summary>
    internal const int MaxTerminalsPerChat = 64;

    /// <summary>The most of an exited terminal's last screen the chat is sent, for a block that was not watching.</summary>
    internal const int MaxExitScreenLines = 400;
    internal const int MaxExitScreenChars = 64 * 1024;

    /// <summary>The most of a terminal's screen one read carries (<see cref="Read"/>): a phone asks every second.</summary>
    internal const int MaxReadLines = 100;
    internal const int MaxReadChars = 8 * 1024;

    /// <summary>How long a kill waits for the exit to be recorded, so the agent's next read sees it.</summary>
    internal static readonly TimeSpan KillSettle = TimeSpan.FromSeconds(5);

    private readonly ProcessRpcHandler _processes;
    private readonly Func<string, string?> _sessionManagerOf;
    private readonly Action<string, object> _notify;
    private readonly ConcurrentDictionary<string, Terminal> _terminals = new(StringComparer.Ordinal);

    /// <param name="sessionManagerOf">The session manager a chat was opened from, when it named one.</param>
    /// <param name="notify">Sends one <c>acp.terminal</c> to the chat (chat id, payload), through its journal.</param>
    public AcpTerminalHost(ProcessRpcHandler processes, Func<string, string?> sessionManagerOf, Action<string, object> notify)
    {
        _processes = processes;
        _sessionManagerOf = sessionManagerOf;
        _notify = notify;
    }

    public async Task<string> CreateAsync(string chatId, AcpTerminalSpec spec, CancellationToken ct)
    {
        if (_terminals.Values.Count(t => t.ChatId == chatId) >= MaxTerminalsPerChat)
            throw new AcpUserFacingException($"This session already holds {MaxTerminalsPerChat} terminals; release some first.");

        var preferred = _sessionManagerOf(chatId);
        var sm = _processes.SessionManagerForAgentTerminal(preferred);
        if (sm is null && _processes.SpawnAgentTerminalOverride is null)
            throw new AcpUserFacingException("No BeagleTerm session is open on this host to run the terminal in.");

        var (program, args) = AcpTerminalCommandLine.Launch(spec.Command, spec.Args, OperatingSystem.IsWindows());
        var line = AcpTerminalCommandLine.Display(spec.Command, spec.Args);
        var buffer = new AcpTerminalOutputBuffer(spec.OutputByteLimit);
        // The exit can be reported at any point from here, before the spawn even returns (a command that
        // fails at once). It always goes through this: the continuation below is attached once the terminal
        // is registered and announced, so no exit is lost between the two and "exited" never precedes
        // "running". Continuations run inline on purpose: the process's last screen is readable only then.
        var ended = new TaskCompletionSource<(int? Code, ManagedProcess? Exiting)>();

        ManagedProcess managed;
        try
        {
            managed = await _processes.SpawnAgentTerminalAsync(sm, program, args, spec.Cwd, spec.Env, buffer.Append,
                (code, exiting) => ended.TrySetResult((code, exiting)), ct).ConfigureAwait(false);
        }
        catch (ProgramBlockedException blocked)
        {
            throw new AcpUserFacingException(blocked.Message);
        }
        catch (WorkingFolderMissingException gone)
        {
            throw new AcpUserFacingException(gone.Message, logMessage: gone.LogMessage);
        }
        catch (ExecutableNotFoundException)
        {
            throw new AcpUserFacingException($"'{spec.Command}' was not found on this host.",
                logMessage: $"{CommandLog.Program(spec.Command)} was not found on this host");
        }
        catch (PtyHost.PtyHostSpawnUnsureException unsure)
        {
            throw new AcpUserFacingException(unsure.Message);
        }

        var created = new Terminal(managed.Id, chatId, line, spec.Cwd, managed.Model.SessionManagerId, buffer);
        _terminals[created.Id] = created;
        ServerLog.Log($"acp terminal: created {created.Id} for chat {chatId}");
        _notify(chatId, new
        {
            sessionId = chatId,
            terminalId = created.Id,
            state = "running",
            command = line,
            cwd = spec.Cwd,
            sessionManagerId = created.SessionManagerId,
        });
        _ = ended.Task.ContinueWith(t => OnExited(created, t.Result.Code, t.Result.Exiting), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return created.Id;
    }

    private void OnExited(Terminal t, int? code, ManagedProcess? exiting)
    {
        if (!t.MarkExited()) return;
        // A command this host ended was ended by a signal on Unix: say which, as the spec has it, with no code.
        var signal = t.KilledBy;
        var exit = signal is not null && !OperatingSystem.IsWindows()
            ? new AcpTerminalExit(null, signal)
            : new AcpTerminalExit(code, null);
        string? screen = null;
        try { screen = exiting?.Pump.TryScreenTail(MaxExitScreenLines, MaxExitScreenChars, joinWrapped: true); }
        catch (Exception ex) { ServerLog.Log($"acp terminal: last screen of {t.Id} unreadable: {ex.GetType().Name}"); }
        t.Exit.TrySetResult(exit);
        _notify(t.ChatId, new
        {
            sessionId = t.ChatId,
            terminalId = t.Id,
            state = "exited",
            command = t.CommandLine,
            cwd = t.Cwd,
            sessionManagerId = t.SessionManagerId,
            exitCode = exit.ExitCode,
            signal = exit.Signal,
            screen,
        });
    }

    public AcpTerminalOutput Output(string chatId, string terminalId)
    {
        var t = Get(chatId, terminalId);
        var (text, truncated) = t.Buffer.Read();
        return new AcpTerminalOutput(text, truncated, t.Exit.Task.IsCompletedSuccessfully ? t.Exit.Task.Result : null);
    }

    public Task<AcpTerminalExit> WaitForExitAsync(string chatId, string terminalId, CancellationToken ct)
        => Get(chatId, terminalId).Exit.Task.WaitAsync(ct);

    public async Task KillAsync(string chatId, string terminalId, CancellationToken ct)
    {
        var t = Get(chatId, terminalId);
        await EndAsync(t).ConfigureAwait(false);
    }

    public async Task ReleaseAsync(string chatId, string terminalId, CancellationToken ct)
    {
        var t = Get(chatId, terminalId);
        await EndAsync(t).ConfigureAwait(false);
        // Invalid for every terminal/* from here; a wait that is still pending gets the exit it waited for.
        _terminals.TryRemove(new KeyValuePair<string, Terminal>(t.Id, t));
        t.Exit.TrySetResult(new AcpTerminalExit(null, null));
        ServerLog.Log($"acp terminal: released {t.Id} for chat {chatId}");
    }

    public async Task ReleaseAllAsync(string chatId)
    {
        foreach (var t in _terminals.Values.Where(t => t.ChatId == chatId).ToList())
        {
            try { await ReleaseAsync(chatId, t.Id, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { ServerLog.Log($"acp terminal: release of {t.Id} failed: {ex.GetType().Name}"); }
        }
    }

    public bool HasRunning(string chatId)
        => _terminals.Values.Any(t => t.ChatId == chatId && !t.Exit.Task.IsCompleted);

    /// <summary>The chat's unreleased terminals as they stand, for <c>acp.attached</c>: what is running now is stated, not inferred from history.</summary>
    internal IReadOnlyList<object> Snapshot(string chatId)
        => _terminals.Values.Where(t => t.ChatId == chatId).OrderBy(t => t.Started).Select(t =>
        {
            var exit = t.Exit.Task.IsCompletedSuccessfully ? t.Exit.Task.Result : null;
            return (object)new
            {
                terminalId = t.Id,
                state = exit is null ? "running" : "exited",
                command = t.CommandLine,
                cwd = t.Cwd,
                sessionManagerId = t.SessionManagerId,
                exitCode = exit?.ExitCode,
                signal = exit?.Signal,
            };
        }).ToList();

    /// <summary>
    /// One of the chat's terminals as it stands, with the end of its screen while it runs (an ended one's last screen
    /// went out with its exit); null when the chat has no such terminal.
    /// </summary>
    internal object? Read(string chatId, string terminalId)
    {
        if (!_terminals.TryGetValue(terminalId, out var t) || t.ChatId != chatId) return null;
        var exit = t.Exit.Task.IsCompletedSuccessfully ? t.Exit.Task.Result : null;
        return new
        {
            terminalId = t.Id,
            state = exit is null ? "running" : "exited",
            exitCode = exit?.ExitCode,
            signal = exit?.Signal,
            screen = exit is null ? _processes.AgentTerminalScreen(t.Id, MaxReadLines, MaxReadChars) : null,
        };
    }

    /// <summary>Ends the command if it still runs, and waits (bounded) for its exit to be recorded.</summary>
    private async Task EndAsync(Terminal t)
    {
        if (t.Exit.Task.IsCompleted) return;
        // Named before the kill: the exit it causes reads it.
        t.KilledBy ??= "SIGHUP";
        var outcome = await _processes.EndAgentTerminalAsync(t.Id).ConfigureAwait(false);
        if (outcome == BeagleTerm.SessionServer.PtyTermination.Outcome.Forced) t.KilledBy = "SIGKILL";
        try { await t.Exit.Task.WaitAsync(KillSettle).ConfigureAwait(false); }
        catch (TimeoutException) { ServerLog.Log($"acp terminal: {t.Id} did not report its exit after a kill"); }
    }

    private Terminal Get(string chatId, string terminalId)
        => _terminals.TryGetValue(terminalId, out var t) && t.ChatId == chatId
            ? t
            : throw new KeyNotFoundException($"No terminal '{terminalId}' is open for this session.");

    private sealed class Terminal(string id, string chatId, string commandLine, string cwd, string? sessionManagerId, AcpTerminalOutputBuffer buffer)
    {
        public string Id { get; } = id;
        public string ChatId { get; } = chatId;
        public string CommandLine { get; } = commandLine;
        public string Cwd { get; } = cwd;
        public string? SessionManagerId { get; } = sessionManagerId;
        public AcpTerminalOutputBuffer Buffer { get; } = buffer;
        public DateTime Started { get; } = DateTime.UtcNow;
        public TaskCompletionSource<AcpTerminalExit> Exit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>The signal this host ended it with, or null when its command ended on its own.</summary>
        public string? KilledBy { get; set; }
        private int _exited;
        public bool MarkExited() => Interlocked.Exchange(ref _exited, 1) == 0;
    }
}
