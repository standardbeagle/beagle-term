using PsBash.Core;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The terminal a session's PowerShell hands to ps-bash (<see cref="HostTerminal"/>): the daemon runs the runspace with no
/// console, so a program that needs a terminal - <c>htop</c>, <c>vim</c>, <c>less</c>, <c>git commit</c>'s editor, the
/// <c>htop</c> in <c>clear &amp;&amp; htop</c> - got pipes and failed ("TERM environment variable not set") or hung. ps-bash asks
/// here whenever such a program would write straight to the screen; captured, piped or redirected output keeps its pipes.
/// <para>
/// ONE terminal per command: the first program that needs it opens a <see cref="CommandTerminal"/>, registered as a process
/// of this session and announced as <c>sm.terminal</c> so the command's block shows it inline; every later program of
/// the same command runs on that same terminal; the command's end closes it (<see cref="Begin"/>'s scope). A program run
/// outside a command (a completion, a prompt) is not given one.
/// </para>
/// </summary>
internal sealed class SessionHostTerminal : IHostTerminal
{
    private static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private Execution? _current;

    /// <summary>The size a new terminal opens at; the client resizes it to its pane once it attaches.</summary>
    internal (int Cols, int Rows) InitialSize { get; set; } = (120, 30);

    /// <summary>
    /// The command <paramref name="executionId"/> may put programs on a terminal until the returned scope ends, which
    /// closes the terminal if one was opened. <paramref name="adopt"/> registers the terminal as a process of the session
    /// and announces it (returning its process id), or returns null to refuse it - programs then keep their pipes.
    /// </summary>
    public IDisposable Begin(string executionId, Func<CommandTerminal, string?> adopt)
    {
        var execution = new Execution(this, executionId, adopt);
        lock (_gate) _current = execution;
        return execution;
    }

    public int? Run(HostTerminalLaunch launch, CancellationToken stop)
    {
        if (!OperatingSystem.IsLinux()) return null;
        Execution? execution;
        lock (_gate) execution = _current;
        if (execution?.TerminalFor(InitialSize) is not { } terminal) return null;

        var environment = new Dictionary<string, string?>(launch.Environment, StringComparer.Ordinal);
        // The daemon has no terminal, so nothing it inherited says what this one is.
        environment["TERM"] = "xterm-256color";
        environment.TryAdd("COLORTERM", "truecolor");
        environment.Remove("COLUMNS");
        environment.Remove("LINES");
        if (execution.ProcessId is { } processId)
        {
            environment[SessionManagerInstance.ProcessIdEnvVar] = processId;
            Provenance.OriginStamp.Apply((k, v) => environment[k] = v, processId);
            environment[ProcessTokens.EnvVar] = ProcessTokens.Issue(processId);
            var question = new Dictionary<string, string>(StringComparer.Ordinal);
            PtyEnvironment.ApplyProgramQuestion(question, processId);
            foreach (var (k, v) in question) environment[k] = v;
        }
        var formats = new Dictionary<string, string>(StringComparer.Ordinal);
        PtyEnvironment.SetViewerFormats(formats, PtyEnvironment.ViewerFormats?.Now.Formats);
        foreach (var (k, v) in formats) environment[k] = v;
        if (PtyEnvironment.DaemonSocketPath is { Length: > 0 } socket) environment[PtyEnvironment.DaemonSocketEnvVar] = socket;
        return terminal.Run(launch.Path, launch.Arguments, launch.WorkingDirectory, environment, stop, StopGrace);
    }

    private void End(Execution execution)
    {
        lock (_gate) if (ReferenceEquals(_current, execution)) _current = null;
    }

    private sealed class Execution(SessionHostTerminal owner, string executionId, Func<CommandTerminal, string?> adopt) : IDisposable
    {
        private readonly object _lock = new();
        private CommandTerminal? _terminal;
        private bool _refused, _ended;

        public string ExecutionId { get; } = executionId;
        public string? ProcessId { get; private set; }

        public CommandTerminal? TerminalFor((int Cols, int Rows) size)
        {
            if (!OperatingSystem.IsLinux()) return null;
            lock (_lock)
            {
                if (_terminal is not null || _refused || _ended) return _terminal;
                var terminal = CommandTerminal.TryOpen(size.Cols, size.Rows, m => ServerLog.Log(m, "host-terminal"));
                if (terminal is null) { _refused = true; return null; }
                string? processId;
                try { processId = adopt(terminal); }
                catch (Exception ex)
                {
                    ServerLog.Log($"host-terminal: {ExecutionId}: not adopted: {ex.GetType().Name}: {ex.Message}");
                    processId = null;
                }
                if (processId is null) { terminal.Dispose(); _refused = true; return null; }
                ProcessId = processId;
                return _terminal = terminal;
            }
        }

        public void Dispose()
        {
            owner.End(this);
            lock (_lock)
            {
                _ended = true;
                if (OperatingSystem.IsLinux()) _terminal?.Close();
            }
        }
    }
}
