using System.Text.RegularExpressions;

namespace BeagleTerm.Utilities;

/// <summary>
/// The environment the user's own interactive shell has: the one owner of "what PATH (and what
/// rc-file exports) does this user's terminal see", for every consumer in this process.
///
/// <para>
/// A session server is a daemon started non-interactively: on WSL through
/// <c>wsl.exe -e sh -c</c>, which reads no rc file at all, and on SSH inside whatever sshd's
/// login shell happened to source. CLI installers put their bin directory on PATH from
/// <c>~/.bashrc</c>, which bash reads for INTERACTIVE shells only, so the daemon's PATH lacks
/// exactly the tools the user runs daily — <c>~/.local/bin/claude</c>, nvm/fnm's node, cargo,
/// bun, pnpm. Everything the daemon starts inherits that bare PATH: a PTY's <c>env claude</c>
/// failed with <c>/usr/bin/env: 'claude': No such file or directory</c>, and a terminal got the
/// distro's node instead of the user's.
/// </para>
/// <para>
/// There used to be two probes for this, and they disagreed. <c>ShellResolver.GetLoginShellPath</c>
/// fed the session hosts; it gave up after 5s and its caller cached the null for the daemon's
/// lifetime. On a cold WSL daemon it ran beside the PowerShell prewarm and measured 5.8s, so every
/// session on that daemon ran with the bare PATH, silently. <c>AgentExecutableResolver</c> had a
/// better one (no cached failure, a backoff, bounded pipe drain) but used it only to find
/// argv[0], so the program started and its children still could not see the PATH. This replaces
/// both: one probe, run once and early, retried after a failure rather than pinned, and — in the
/// daemon — applied to the process environment, which every child is built from.
/// </para>
/// <para>
/// The probe never makes the daemon's own launch interactive. An interactive shell as the
/// daemon's parent would read the tty, take job control, and print rc noise into the bootstrap
/// handshake; asking a throwaway shell once, with stdin closed, has none of those problems.
/// </para>
/// </summary>
public static class UserShellEnvironment
{
    /// <summary>Where the probe stands. <see cref="NotApplicable"/> on Windows, which has no rc files.</summary>
    public enum Status { NotApplicable, Pending, Ready, Failed }

    /// <summary>
    /// What the user's shell reported: every exported variable, by name, and the aliases its rc
    /// files defined (<see cref="ShellAliases"/>).
    /// </summary>
    public sealed record Snapshot(IReadOnlyDictionary<string, string> Variables, string Shell, TimeSpan Elapsed,
        IReadOnlyDictionary<string, string>? Aliases = null)
    {
        /// <summary>
        /// The aliases the user's interactive shell has once its rc files ran — <c>alias cdsp='claude
        /// --dangerously-skip-permissions'</c> in <c>~/.bashrc</c>. A session imports them so a line
        /// typed in BeagleTerm means what it means in the user's own terminal on that host.
        /// </summary>
        public IReadOnlyDictionary<string, string> ShellAliases => Aliases ?? EmptyAliases;

        public string? Path => Variables.TryGetValue("PATH", out var path) ? path : null;

        public string[] PathEntries => SplitPath(Path);
    }

    /// <summary>
    /// One probe's outcome. <see cref="Variables"/> is non-null exactly when the shell reported;
    /// <see cref="Failure"/> says why it did not, in fixed text plus numbers (it is logged and shown).
    /// </summary>
    internal readonly record struct ProbeResult(IReadOnlyDictionary<string, string>? Variables, string? Failure,
        IReadOnlyDictionary<string, string>? Aliases = null);

    private static readonly IReadOnlyDictionary<string, string> EmptyAliases =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// How long the shell gets to report. Generous on purpose: the probe runs in the background,
    /// and each caller waits only as long as it can afford (<see cref="WaitFor"/>), so a slow rc
    /// file delays nothing that does not need the answer — while a short deadline is what turned
    /// one cold start into a whole daemon lifetime of the wrong PATH.
    /// </summary>
    internal static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How long a failed probe is trusted as "no answer" before the shell is asked again.</summary>
    internal static readonly TimeSpan FailedProbeBackoff = TimeSpan.FromSeconds(60);

    private const string Marker = "__BEAGLE_SHELL_ENV__";
    private const string AliasMarker = "__BEAGLE_SHELL_ALIASES__";

    /// <summary>This process's one prober. Tests build their own (<see cref="Prober"/>) rather than share it.</summary>
    internal static Prober Shared { get; private set; } = new();

    /// <summary>The last successful report, or null.</summary>
    public static Snapshot? Current => Shared.Current;

    /// <summary>Why the last probe failed, while it stands as the latest outcome; null otherwise.</summary>
    public static string? LastFailure => Shared.LastFailure;

    public static Status CurrentStatus => Shared.CurrentStatus;

    /// <summary>
    /// Starts a probe unless one is known, running, or recently failed. Never blocks. The task
    /// completes with the snapshot, or null when there is none to give.
    /// </summary>
    public static Task<Snapshot?> StartProbe(Action<string>? log = null) => Shared.StartProbe(log);

    /// <summary>
    /// The snapshot, waiting up to <paramref name="budget"/> for a probe (starting one if needed).
    /// A probe that outlives the budget keeps running; its answer lands for the next caller —
    /// and, in the daemon, in the process environment (<see cref="ApplyToProcessWhenReady"/>).
    /// </summary>
    public static Snapshot? WaitFor(TimeSpan budget, Action<string>? log = null) => Shared.WaitFor(budget, log);

    /// <summary>
    /// Makes every successful report also update THIS process's environment, so every child it
    /// starts — PTYs, pipes, runspaces, agents — sees the user's PATH without each spawn site
    /// having to ask. For the session-server daemon only: the GUI's own environment is the
    /// desktop's, and it hands nothing to a child without a session server in between.
    /// </summary>
    public static void ApplyToProcessWhenReady(Action<string>? log = null) =>
        Shared.OnReady(snapshot => ApplyToProcess(snapshot, log));

    /// <summary>
    /// The probe's state: the last answer, the one in flight, and when it last failed. One per
    /// process in production (<see cref="Shared"/>); an instance per test, so a test's fake shell
    /// and clock can never be consulted by a session some parallel test is building.
    /// </summary>
    internal sealed class Prober
    {
        private readonly object _gate = new();
        private readonly Func<string, ProbeResult> _probe;
        private readonly Func<DateTime> _clock;
        private readonly bool _applicable;
        private Snapshot? _snapshot;
        private Task<Snapshot?>? _inflight;
        private DateTime? _failedAt;
        private string? _lastFailure;
        private Action<Snapshot>? _onReady;

        /// <param name="probe">Asks a shell; defaults to running the user's real one.</param>
        /// <param name="clock">The backoff's clock; defaults to <see cref="DateTime.UtcNow"/>.</param>
        /// <param name="applicable">False makes every probe a no-op; defaults to "not Windows".</param>
        public Prober(Func<string, ProbeResult>? probe = null, Func<DateTime>? clock = null, bool? applicable = null)
        {
            _probe = probe ?? (shell => RunProbe(shell, ProbeTimeout));
            _clock = clock ?? (() => DateTime.UtcNow);
            _applicable = applicable ?? !OperatingSystem.IsWindows();
        }

        public Snapshot? Current
        {
            get { lock (_gate) return _snapshot; }
        }

        public string? LastFailure
        {
            get { lock (_gate) return _snapshot is null ? _lastFailure : null; }
        }

        public Status CurrentStatus
        {
            get
            {
                lock (_gate)
                {
                    if (_snapshot is not null) return Status.Ready;
                    if (!_applicable) return Status.NotApplicable;
                    if (_inflight is not null) return Status.Pending;
                    return _failedAt is not null ? Status.Failed : Status.Pending;
                }
            }
        }

        public Task<Snapshot?> StartProbe(Action<string>? log)
        {
            lock (_gate)
            {
                if (_snapshot is not null) return Task.FromResult<Snapshot?>(_snapshot);
                // Windows has no rc files to ask: its User/Machine PATH is read from the registry
                // by the callers that need it (AgentExecutableResolver, ShellResolver.GetCurrentPath).
                if (!_applicable) return Task.FromResult<Snapshot?>(null);
                if (_inflight is not null) return _inflight;
                if (_failedAt is { } failedAt && _clock() - failedAt < FailedProbeBackoff)
                    return Task.FromResult<Snapshot?>(null);

                // A dedicated thread, never the pool: the probe blocks for as long as the shell
                // takes, and on a cold daemon the pool is exactly what everything else waits on.
                _inflight = Task.Factory.StartNew(() => RunAndRecord(log), CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
                return _inflight;
            }
        }

        public Snapshot? WaitFor(TimeSpan budget, Action<string>? log)
        {
            var task = StartProbe(log);
            try
            {
                return task.Wait(budget) ? task.Result : null;
            }
            catch (AggregateException)
            {
                return null; // RunAndRecord catches everything; this is belt and braces
            }
        }

        /// <summary>Runs <paramref name="onReady"/> with the report now if there is one, and on every later one.</summary>
        public void OnReady(Action<Snapshot> onReady)
        {
            Snapshot? ready;
            lock (_gate)
            {
                _onReady = onReady;
                ready = _snapshot;
            }
            if (ready is not null) onReady(ready);
        }

        private Snapshot? RunAndRecord(Action<string>? log)
        {
            var started = DateTime.UtcNow;
            var shell = ResolveShell();
            ProbeResult result;
            try
            {
                result = _probe(shell);
            }
            catch (Exception ex)
            {
                result = new ProbeResult(null, $"the shell could not be run ({ex.GetType().Name})");
            }
            var elapsed = DateTime.UtcNow - started;

            Snapshot? snapshot = null;
            Action<Snapshot>? onReady;
            lock (_gate)
            {
                _inflight = null;
                if (result.Variables is { } variables)
                {
                    snapshot = _snapshot = new Snapshot(variables, shell, elapsed, result.Aliases);
                    _failedAt = null;
                    _lastFailure = null;
                }
                else
                {
                    _failedAt = _clock();
                    _lastFailure = result.Failure ?? "the shell did not report its environment";
                }
                onReady = _onReady;
            }

            if (snapshot is null)
            {
                log?.Invoke($"user shell environment probe ({shell}) failed after {elapsed.TotalMilliseconds:F0}ms: " +
                    $"{result.Failure}; asking again in {FailedProbeBackoff.TotalSeconds:F0}s at the earliest");
                return null;
            }

            log?.Invoke($"user shell environment probe ({shell}) reported {snapshot.Variables.Count} variables " +
                $"and {snapshot.ShellAliases.Count} aliases in {elapsed.TotalMilliseconds:F0}ms");
            try { onReady?.Invoke(snapshot); }
            catch (Exception ex) { log?.Invoke($"user shell environment could not be applied: {ex.GetType().Name}"); }
            return snapshot;
        }

        /// <summary>Installs a report as if the shell had made it. Test seam.</summary>
        internal void Set(IReadOnlyDictionary<string, string> variables,
            IReadOnlyDictionary<string, string>? aliases = null, string shell = "test-shell")
        {
            lock (_gate)
            {
                _snapshot = new Snapshot(variables, shell, TimeSpan.Zero, aliases);
                _failedAt = null;
                _lastFailure = null;
            }
        }
    }

    private static void ApplyToProcess(Snapshot snapshot, Action<string>? log)
    {
        var applied = ApplyTo(snapshot, Environment.GetEnvironmentVariable, Environment.SetEnvironmentVariable);
        // E2E only: the shell's entries go first, and with them the installed agent CLIs.
        AgentStandIns.Current.ApplyToProcessPath();
        log?.Invoke(applied.Count == 0
            ? "user shell environment: nothing to add to the process environment"
            : $"user shell environment applied to the process: {string.Join(", ", applied)}");
    }

    /// <summary>
    /// Writes <paramref name="snapshot"/> over an environment, returning the names it changed.
    /// <list type="bullet">
    /// <item>PATH is the shell's, followed by any entry of the current PATH the shell dropped —
    /// the shell inherited the current PATH, so it normally contains it already, and an entry
    /// the daemon was started with (WSL's <c>/usr/lib/wsl/lib</c>) is never lost.</item>
    /// <item>Any other variable is ADDED only when the environment does not have it. What the
    /// daemon was started with — its instance, its socket directory, the transport's own
    /// variables — is never overridden by an rc file.</item>
    /// <item>Shell-session state (<see cref="IsShellSessionState"/>) is never copied: a prompt,
    /// SHLVL, the probe's own PWD and terminal size describe the throwaway shell, not the user.</item>
    /// </list>
    /// </summary>
    internal static IReadOnlyList<string> ApplyTo(Snapshot snapshot,
        Func<string, string?> get, Action<string, string?> set)
    {
        var changed = new List<string>();
        foreach (var (name, value) in snapshot.Variables)
        {
            if (name == "PATH")
            {
                var merged = MergePath(value, get("PATH"));
                if (!string.Equals(merged, get("PATH"), StringComparison.Ordinal))
                {
                    set("PATH", merged);
                    changed.Add("PATH");
                }
                continue;
            }

            if (IsShellSessionState(name) || get(name) is not null) continue;
            set(name, value);
            changed.Add(name);
        }
        return changed;
    }

    /// <summary>
    /// The shell's PATH, then any entry of <paramref name="current"/> it does not already list, each folder once.
    /// The probed shell starts from the daemon's PATH and rc files prepend to it without looking, and a daemon that
    /// replaces itself hands its PATH on: without this every update adds the same folders again (1,140 entries after
    /// 360 updates, and each failed lookup searches them all). A folder made for one shell (fnm's, under the runtime
    /// directory) has a new name each time, so an inherited one goes as soon as the shell brings its own.
    /// </summary>
    internal static string MergePath(string shellPath, string? current)
    {
        var inherited = new HashSet<string>(SplitPath(current), StringComparer.Ordinal);
        var entries = SplitPath(shellPath).Concat(SplitPath(current)).Distinct(StringComparer.Ordinal).ToList();
        if (entries.Any(e => IsPerShellFolder(e) && !inherited.Contains(e)))
            entries.RemoveAll(e => IsPerShellFolder(e) && inherited.Contains(e));
        return string.Join(System.IO.Path.PathSeparator, entries);
    }

    private static bool IsPerShellFolder(string entry) => entry.StartsWith("/run/user/", StringComparison.Ordinal);

    private static readonly HashSet<string> SessionStateNames = new(StringComparer.Ordinal)
    {
        "_", "PWD", "OLDPWD", "SHLVL", "PS1", "PS2", "PS3", "PS4", "PROMPT", "RPROMPT", "PROMPT_COMMAND",
        "TERM", "TERM_PROGRAM", "TERM_PROGRAM_VERSION", "COLORTERM", "COLUMNS", "LINES",
        "HISTFILE", "HISTSIZE", "HISTFILESIZE", "HISTCONTROL", "HISTIGNORE", "HISTTIMEFORMAT",
        "BASHOPTS", "SHELLOPTS", "MAIL", "MAILCHECK", "TMUX", "TMUX_PANE", "STY", "WINDOW",
        "SSH_CLIENT", "SSH_CONNECTION", "SSH_TTY", "SSH_ORIGINAL_COMMAND",
        "XDG_RUNTIME_DIR", "XDG_SESSION_ID", "XDG_SESSION_TYPE", "XDG_SESSION_CLASS",
        // The PowerShell engine reads this from the process to find its modules; an rc file's
        // value would point the embedded SDK at a different module tree.
        "PSModulePath",
    };

    /// <summary>
    /// A variable that describes the probing shell itself or the daemon's own wiring, never the
    /// user's environment. <c>XDG_RUNTIME_DIR</c> and <c>BEAGLETERM_*</c> decide where the daemon's
    /// socket lives: one an rc file set must never move it.
    /// </summary>
    internal static bool IsShellSessionState(string name) =>
        SessionStateNames.Contains(name)
        || name.StartsWith("BASH_", StringComparison.Ordinal)
        || name.StartsWith("BEAGLE", StringComparison.Ordinal);

    internal static string[] SplitPath(string? path) =>
        string.IsNullOrEmpty(path)
            ? []
            : path.Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// The user's shell: <c>$SHELL</c> when it exists, else the passwd entry's, else bash, else sh.
    /// A daemon started through <c>wsl.exe -e</c> may have no <c>$SHELL</c> at all.
    /// </summary>
    internal static string ResolveShell()
    {
        var shell = Environment.GetEnvironmentVariable("SHELL");
        if (!string.IsNullOrWhiteSpace(shell) && File.Exists(shell)) return shell;
        if (PasswdShell(Environment.UserName) is { } fromPasswd && File.Exists(fromPasswd)) return fromPasswd;
        return File.Exists("/bin/bash") ? "/bin/bash" : "/bin/sh";
    }

    private static string? PasswdShell(string user)
    {
        try
        {
            foreach (var line in File.ReadLines("/etc/passwd"))
            {
                var fields = line.Split(':');
                if (fields.Length >= 7 && fields[0] == user) return fields[6].Trim();
            }
        }
        catch { /* no passwd file to read: not an error, just no answer */ }
        return null;
    }

    /// <summary>
    /// Runs <paramref name="shell"/> interactively (rc files) as a login shell (profile files),
    /// stdin closed so it cannot stop on the tty, and reads its aliases and then its exported
    /// environment, each after a marker — an rc file may print anything before them.
    /// </summary>
    internal static ProbeResult RunProbe(string shell, TimeSpan timeout)
    {
        // Aliases first: the environment section runs to the end of the output.
        var script = $"printf '\\n%s\\n' {AliasMarker}; alias -p 2>/dev/null || alias 2>/dev/null; " +
                     $"printf '\\n%s\\n' {Marker}; env -0 2>/dev/null || env";
        var result = ProcessRunner.RunCappedAsync(shell, ["-ilc", script], CancellationToken.None,
            new ProcessRunner.Options
            {
                Timeout = timeout,
                NullStandardInput = true,
                MaxOutputBytes = 4 * 1024 * 1024,
            }).GetAwaiter().GetResult();

        if (ParseReport(result.Stdout) is { } variables)
            return new ProbeResult(variables, null, ParseAliasReport(result.Stdout));

        return new ProbeResult(null, result.TimedOut
            ? $"the shell did not answer within {timeout.TotalSeconds:F0}s"
            : $"the shell exited ({result.ExitCode}) without reporting its environment");
    }

    private static readonly Regex VariableName = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);

    /// <summary>
    /// The variables after the LAST marker line, or null when there is no marker or no PATH. NUL
    /// separated when the host's <c>env</c> has <c>-0</c>, else one per line (a multi-line value is
    /// then cut short, which is the most a plain <c>env</c> can say). Exported bash functions
    /// (<c>BASH_FUNC_x%%</c>) and any other name that is not a variable name are dropped.
    /// </summary>
    internal static IReadOnlyDictionary<string, string>? ParseReport(string stdout)
    {
        var at = stdout.LastIndexOf(Marker + "\n", StringComparison.Ordinal);
        if (at < 0) return null;
        var body = stdout[(at + Marker.Length + 1)..];

        var records = body.Contains('\0') ? body.Split('\0') : body.Split('\n');
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            var eq = record.IndexOf('=');
            if (eq <= 0) continue;
            var name = record[..eq];
            if (!VariableName.IsMatch(name)) continue;
            variables[name] = record[(eq + 1)..];
        }
        return variables.ContainsKey("PATH") ? variables : null;
    }

    /// <summary>
    /// The aliases between the alias marker and the environment marker: <c>alias -p</c>'s output,
    /// <c>alias name='value'</c> per alias with a quote written <c>'\''</c> (bash), or the same
    /// without the <c>alias</c> keyword (dash, zsh's plain <c>alias</c>). An entry that does not
    /// read as one — fish's <c>alias name 'value'</c>, a name no shell would accept — is skipped.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> ParseAliasReport(string stdout)
    {
        var end = stdout.LastIndexOf("\n" + Marker + "\n", StringComparison.Ordinal);
        if (end < 0) return EmptyAliases;
        var at = stdout.LastIndexOf(AliasMarker + "\n", end, StringComparison.Ordinal);
        if (at < 0) return EmptyAliases;
        return ParseAliasDefinitions(stdout[(at + AliasMarker.Length + 1)..end]);
    }

    private static readonly Regex AliasName = new(@"^[A-Za-z0-9_.][A-Za-z0-9_.:+,@%!-]*$", RegexOptions.CultureInvariant);

    /// <summary>
    /// Reads <c>[alias ]name=value</c> entries, one per line except where a quoted value spans
    /// lines. The value is one shell word: single quotes, double quotes (with <c>\</c> escaping
    /// <c>$ ` " \</c> and a newline) and backslash escapes are removed as the shell would.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> ParseAliasDefinitions(string text)
    {
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            if (i >= text.Length) break;

            var lineEnd = text.IndexOf('\n', i);
            if (lineEnd < 0) lineEnd = text.Length;
            if (string.CompareOrdinal(text, i, "alias ", 0, 6) == 0)
            {
                i += 6;
                while (i < lineEnd && text[i] is ' ' or '\t') i++;
                if (string.CompareOrdinal(text, i, "-- ", 0, 3) == 0) i += 3;
            }

            var eq = text.IndexOf('=', i, lineEnd - i);
            if (eq <= i) { i = lineEnd; continue; }
            var name = text[i..eq];
            if (!AliasName.IsMatch(name)) { i = lineEnd; continue; }

            if (ReadShellWord(text, eq + 1) is not { } word) { i = lineEnd; continue; }
            aliases[name] = word.Value;
            i = word.Next;
        }
        return aliases;
    }

    /// <summary>One shell word starting at <paramref name="start"/>; null on an unterminated quote.</summary>
    private static (string Value, int Next)? ReadShellWord(string text, int start)
    {
        var value = new System.Text.StringBuilder();
        var i = start;
        while (i < text.Length)
        {
            var c = text[i];
            if (c is ' ' or '\t' or '\n' or '\r') break;
            if (c == '\'')
            {
                var close = text.IndexOf('\'', i + 1);
                if (close < 0) return null;
                value.Append(text, i + 1, close - i - 1);
                i = close + 1;
            }
            else if (c == '"')
            {
                i++;
                while (true)
                {
                    if (i >= text.Length) return null;
                    var d = text[i];
                    if (d == '"') { i++; break; }
                    if (d == '\\' && i + 1 < text.Length && text[i + 1] is '$' or '`' or '"' or '\\' or '\n')
                    {
                        if (text[i + 1] != '\n') value.Append(text[i + 1]);
                        i += 2;
                        continue;
                    }
                    value.Append(d);
                    i++;
                }
            }
            else if (c == '\\' && i + 1 < text.Length)
            {
                if (text[i + 1] != '\n') value.Append(text[i + 1]);
                i += 2;
            }
            else
            {
                value.Append(c);
                i++;
            }
        }
        return (value.ToString(), i);
    }

    /// <summary>Replaces the shared prober with a fresh one. Test seam.</summary>
    internal static void ResetForTest() => Shared = new Prober();

    /// <summary>
    /// For a runspace host (docs/design/live-upgrade.md §11.5): this process takes its daemon's answer
    /// and never runs the probe itself. The daemon waited for its own probe before starting the host,
    /// applied the PATH to its environment (which the host inherited) and passes the snapshot along,
    /// so a session's aliases are the same in a host as in the daemon. Null (the daemon had no answer,
    /// or the platform asks no shell) makes every probe a no-op: a host that probed on its own would
    /// spend up to 10s of its first session on a question its daemon already gave up on.
    /// </summary>
    public static void Inherit(Snapshot? snapshot)
    {
        var prober = new Prober(_ => new ProbeResult(null, "a runspace host never asks the shell; its daemon does"),
            applicable: snapshot is not null);
        if (snapshot is not null) prober.Set(snapshot.Variables, snapshot.Aliases, snapshot.Shell);
        Shared = prober;
    }

    /// <summary>Installs a report in the shared prober as if the shell had made it. Test seam.</summary>
    internal static void SetForTest(IReadOnlyDictionary<string, string> variables,
        IReadOnlyDictionary<string, string>? aliases = null)
    {
        // Applicable regardless of platform, so a test can stand in for a Unix host on Windows.
        var prober = new Prober(applicable: true);
        prober.Set(variables, aliases);
        Shared = prober;
    }
}
