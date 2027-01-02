using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities.ClaudeAccounts;

namespace BeagleTerm.SessionServer.Capabilities.UiActions;

/// <summary>A terminal a run asked to open (<c>action.result {open}</c>), checked.</summary>
internal sealed record UiActionOpen(IReadOnlyList<string> Argv, string Cwd, string? Title, string Placement);

/// <summary>
/// The runs of this host's actions (docs/features/ui-actions.md "Context", "What the command is given", "Results"):
/// resolving the context from the facts a window or a terminal sent, starting the command as a terminal no desktop
/// shows, taking its result and carrying it out, and noticing its end. Spawning and telling a window are the session
/// server's, wired as delegates, so the rules here are tested without a session manager.
/// </summary>
internal sealed class UiActionRunner
{
    internal const string RunningState = "running";
    internal const string DoneState = "done";
    internal const string FailedState = "failed";
    internal static readonly TimeSpan KeepEnded = TimeSpan.FromMinutes(10);

    /// <summary>Starts an action's command: argv, cwd, the extra environment. Returns the daemon process id.</summary>
    internal required Func<IReadOnlyList<string>, string, IReadOnlyDictionary<string, string>, CancellationToken, Task<string>> SpawnHeadless { get; init; }

    /// <summary>Starts a terminal a result asked for and asks the window to show it; returns its process id and the desktop asked for.</summary>
    internal required Func<UiActionOpen, string?, bool, CancellationToken, Task<(string ProcessId, string? Desktop)>> SpawnPlaced { get; init; }

    /// <summary>Tells the window a run belongs to about it (<c>action.resulted</c>).</summary>
    internal Action<Run, UiActionRunWire>? Notify { get; set; }

    /// <summary>The last lines a run's terminal showed, for a failure the command did not explain.</summary>
    internal Func<string, string?>? TailOf { get; set; }

    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>This host's name, as a run's context gives it.</summary>
    internal string HostName { get; init; } = Environment.MachineName;

    /// <summary>The home directory a run with no folder starts in.</summary>
    internal string Home { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>The repository a folder is in; a test seam.</summary>
    internal Func<string, RepoIdentity> Repo { get; init; } = RepoIdentityResolver.Resolve;

    private readonly object _gate = new();
    private readonly Dictionary<string, Run> _runs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _runOfProcess = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int?> _earlyExits = new(StringComparer.Ordinal);
    private int _spawning;

    internal sealed class Run
    {
        public required string RunId { get; init; }
        public required UiAction Action { get; init; }
        public required UiActionContext Context { get; init; }
        public required DateTime StartedAt { get; init; }
        /// <summary>The window client that started it; null for a run a terminal started.</summary>
        public string? WindowClientId { get; init; }
        public string? ProcessId { get; set; }
        public string State { get; set; } = RunningState;
        public int? ExitCode { get; set; }
        public DateTime? EndedAt { get; set; }
        public UiActionResultWire? Result { get; set; }
        public string? Error { get; set; }
        /// <summary>A result's terminal is being started; guarded by the runner's lock.</summary>
        public bool Opening { get; set; }
        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public UiActionRunWire Wire() =>
            new(RunId, Action.Id, Action.Title, ProcessId, State, ExitCode, StartedAt, EndedAt, Context, Result, Error);
    }

    /// <summary>A refusal: the message, the reason, and the field.</summary>
    internal sealed record Refusal(string Message, string Reason, string? Field = null);

    // ---- context ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// A folder the window or a caller named, checked and canonicalised: absolute, no <c>..</c>, an existing directory on
    /// this host. Null path in → null out. A refusal for anything else.
    /// </summary>
    internal static string? CheckFolder(string? raw, out Refusal? refused)
    {
        refused = null;
        if (raw is null) return null;
        if (raw.Length == 0 || raw.Length > UiActionRules.MaxPathChars || raw.Any(char.IsControl))
        {
            refused = new("The folder is not a path on this host", "bad-path", "path");
            return null;
        }
        if (!Path.IsPathFullyQualified(raw))
        {
            refused = new("The folder must be an absolute path on the action's host", "bad-path", "path");
            return null;
        }
        if (raw.Split('/', '\\').Any(s => s == ".."))
        {
            refused = new("The folder must not contain ..", "bad-path", "path");
            return null;
        }
        string full;
        try { full = Path.GetFullPath(raw); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            refused = new("The folder is not a path on this host", "bad-path", "path");
            return null;
        }
        if (!Directory.Exists(full))
        {
            refused = new("No such folder on this host", "bad-path", "path");
            return null;
        }
        return Path.TrimEndingDirectorySeparator(full) is { Length: > 0 } t ? t : full;
    }

    private static string? Fact(JsonElement? context, string name)
    {
        if (context is not { ValueKind: JsonValueKind.Object } c || !c.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String)
            return null;
        var s = v.GetString();
        return s is { Length: > 0 and <= 128 } && !s.Any(char.IsControl) ? s : null;
    }

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>The context a run is given: the facts sent, checked, and what the daemon reads about the folder.</summary>
    internal UiActionContext? ResolveContext(JsonElement? context, string by, string? callerProcessId, out Refusal? refused)
    {
        string? rawPath = context is { ValueKind: JsonValueKind.Object } c && c.TryGetProperty("path", out var p)
            ? p.ValueKind switch { JsonValueKind.String => p.GetString(), JsonValueKind.Null => null, _ => "" }
            : null;
        var path = CheckFolder(rawPath, out refused);
        if (refused is not null) return null;
        string? root = null, main = null, branch = null;
        var worktree = false;
        if (path is not null)
        {
            RepoIdentity repo;
            try { repo = Repo(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { repo = new RepoIdentity(RepoIdentityStates.Error); }
            if (repo.State == RepoIdentityStates.Repo)
            {
                root = repo.Root;
                main = repo.MainRoot;
                branch = repo.Branch;
                worktree = repo.IsLinkedWorktree && root is not null
                    && string.Equals(Path.TrimEndingDirectorySeparator(root), path, PathComparison);
            }
        }
        return new UiActionContext(HostName, path, root, main, branch, worktree,
            Fact(context, "desktopId"), Fact(context, "paneId"), Fact(context, "processId"), by, callerProcessId);
    }

    /// <summary>Whether <paramref name="action"/>'s <c>when</c> holds in <paramref name="ctx"/>; null when it does, else why not.</summary>
    internal static string? NotApplicable(UiAction action, UiActionContext ctx) => action.When switch
    {
        UiActionRules.WhenRepo when ctx.Path is null => "it needs a folder",
        UiActionRules.WhenRepo when ctx.RepoRoot is null => "the folder is not in a git repository",
        UiActionRules.WhenWorktree when ctx.Path is null => "it needs a folder",
        UiActionRules.WhenWorktree when !ctx.IsWorktree => "the folder is not a linked worktree's root",
        _ => null,
    };

    /// <summary>The context as the wire spells it (camelCase), for a script reading BEAGLE_ACTION_CONTEXT.</summary>
    private static readonly JsonSerializerOptions ContextJson = new(JsonSerializerDefaults.Web);

    /// <summary>The variables a run's command is given beside a terminal's own (docs: "What the command is given").</summary>
    internal static Dictionary<string, string> EnvironmentOf(UiAction action, string runId, UiActionContext ctx) => new(StringComparer.Ordinal)
    {
        ["BEAGLE_ACTION_ID"] = action.Id,
        ["BEAGLE_ACTION_RUN"] = runId,
        ["BEAGLE_ACTION_TITLE"] = action.Title.TrimEnd('…', '.', ' ') is { Length: > 0 } t ? t : action.Title,
        ["BEAGLE_ACTION_PATH"] = ctx.Path ?? "",
        ["BEAGLE_ACTION_REPO"] = ctx.RepoRoot ?? "",
        ["BEAGLE_ACTION_MAIN_REPO"] = ctx.MainRoot ?? "",
        ["BEAGLE_ACTION_BRANCH"] = ctx.Branch ?? "",
        ["BEAGLE_ACTION_WORKTREE"] = ctx.IsWorktree ? "1" : "0",
        ["BEAGLE_ACTION_DESKTOP"] = ctx.DesktopId ?? "",
        ["BEAGLE_ACTION_PANE"] = ctx.PaneId ?? "",
        ["BEAGLE_ACTION_BY"] = ctx.By,
        ["BEAGLE_ACTION_CALLER"] = ctx.CallerProcessId ?? "",
        ["BEAGLE_ACTION_CONTEXT"] = JsonSerializer.Serialize(ctx, ContextJson),
    };

    // ---- runs ------------------------------------------------------------------------------------------------------

    /// <summary>Starts a run. The run, or a refusal (<c>not-applicable</c>, <c>not-installed</c>, <c>spawn-failed</c>).</summary>
    internal async Task<(Run? Run, Refusal? Refused)> StartAsync(UiAction action, UiActionContext ctx, string? windowClientId, CancellationToken ct)
    {
        if (NotApplicable(action, ctx) is { } why)
            return (null, new($"{action.Title} does not apply here: {why}", "not-applicable", "context"));
        var run = new Run
        {
            RunId = "run-" + Guid.NewGuid().ToString("N")[..12],
            Action = action,
            Context = ctx,
            StartedAt = Time.GetUtcNow().UtcDateTime,
            WindowClientId = windowClientId,
        };
        lock (_gate)
        {
            Prune();
            // Every run kept is still running: refuse, rather than forget one whose waiters would then never hear.
            if (_runs.Count >= UiActionRules.MaxKeptRuns)
                return (null, new("Too many actions are running on this host; wait for one to finish", "too-many-runs"));
            _runs[run.RunId] = run;
            _spawning++;
        }
        string processId;
        try
        {
            processId = await SpawnHeadless(action.Command, ctx.Path ?? Home, EnvironmentOf(action, run.RunId, ctx), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _runs.Remove(run.RunId);
                EndSpawnLocked();
            }
            if (ex is OperationCanceledException) throw;
            return (null, ex switch
            {
                ProgramBlockedException blocked => new(blocked.Message, blocked.Reason, "command"),
                WorkingFolderMissingException gone => new(gone.Message, gone.Reason),
                ClaudeAccountNotMountedException account => new(account.Message, account.Reason),
                ExecutableNotFoundException => new($"{Path.GetFileName(action.Command[0])} is not installed on this host", "not-installed", "command"),
                PtyHost.PtyHostSpawnUnsureException unsure => new(unsure.Message, PtyHost.PtyHostSpawnUnsureException.Reason),
                _ => new($"{action.Title} could not be started", "spawn-failed"),
            });
        }
        bool exitedEarly;
        int? earlyCode;
        lock (_gate)
        {
            run.ProcessId = processId;
            _runOfProcess[processId] = run.RunId;
            exitedEarly = _earlyExits.Remove(processId, out earlyCode);
            EndSpawnLocked();
        }
        // Its PTY reported the exit before the spawn returned the id: end the run now, as OnExited would have.
        if (exitedEarly) OnExited(processId, earlyCode);
        return (run, null);
    }

    internal Run? Get(string runId)
    {
        lock (_gate) return _runs.GetValueOrDefault(runId);
    }

    /// <summary>Test seam: every run kept.</summary>
    internal IReadOnlyList<Run> Runs()
    {
        lock (_gate) return _runs.Values.ToArray();
    }

    internal Run? OfProcess(string processId)
    {
        lock (_gate) return _runOfProcess.TryGetValue(processId, out var id) ? _runs.GetValueOrDefault(id) : null;
    }

    /// <summary>Whether a process is a run's command (kept out of the dock's Unplaced list).</summary>
    internal bool IsRunProcess(string processId)
    {
        lock (_gate) return _runOfProcess.ContainsKey(processId);
    }

    /// <summary>Checks an <c>open</c> request: a terminal's argv (empty: the host's shell), an existing absolute folder, a title, a placement.</summary>
    internal static UiActionOpen? CheckOpen(JsonElement open, out Refusal? refused)
    {
        refused = null;
        if (open.ValueKind != JsonValueKind.Object)
        {
            refused = new("open must be an object", "bad-open", "open");
            return null;
        }
        if (UiActionText.ParseArgv(open, "argv", out var argv) is { } bad)
        {
            refused = new(bad.Message, "bad-open", "open.argv");
            return null;
        }
        var rawCwd = open.TryGetProperty("cwd", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : "";
        var cwd = CheckFolder(rawCwd, out var badCwd);
        if (cwd is null)
        {
            refused = new(badCwd?.Message ?? "open needs a folder", "bad-open", "open.cwd");
            return null;
        }
        var title = open.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String
            ? UiActionText.OneLine(t.GetString(), UiActionRules.MaxTitleChars) : null;
        var placement = open.TryGetProperty("placement", out var pl) && pl.ValueKind == JsonValueKind.String ? pl.GetString() : UiActionRules.PlacementTile;
        if (placement is not (UiActionRules.PlacementTile or UiActionRules.PlacementDesktop))
        {
            refused = new("placement must be tile or desktop", "bad-open", "open.placement");
            return null;
        }
        return new UiActionOpen(argv, cwd, title, placement!);
    }

    /// <summary>
    /// A run's own command reports its result: the toast, and a terminal to open. The terminal is started and shown before
    /// the window hears of it. Refusals: <c>not-a-run</c> (the caller is no run's command), <c>bad-*</c>, <c>open-failed</c>.
    /// </summary>
    internal async Task<(Run? Run, Refusal? Refused)> ResultAsync(string callerProcessId, JsonElement request, CancellationToken ct)
    {
        if (OfProcess(callerProcessId) is not { } run || run.State != RunningState)
            return (null, new("Only a running action's own command reports its result", "not-a-run"));
        string? S(string name) => request.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        var toast = S("toast") is { } rawToast ? UiActionText.OneLine(rawToast, UiActionRules.MaxToastChars) : null;
        if (toast is { Length: > UiActionRules.MaxToastChars })
            toast = toast[..(UiActionRules.MaxToastChars - 1)] + "…";
        var tone = S("tone");
        if (tone is not null && !UiActionRules.Tones.Contains(tone))
            return (null, new("tone must be ok, info, warn or bad", "bad-tone", "tone"));

        UiActionOpen? open = null;
        if (request.TryGetProperty("open", out var o) && o.ValueKind != JsonValueKind.Null)
        {
            open = CheckOpen(o, out var badOpen);
            if (open is null) return (null, badOpen);
            // Claimed under the lock before the spawn: two results racing must not open two terminals.
            lock (_gate)
            {
                if (run.Opening || run.Result?.Opened is not null)
                    return (null, new("This run already opened a terminal", "already-opened", "open"));
                run.Opening = true;
            }
        }

        UiActionOpenedWire? opened = null;
        if (open is not null)
        {
            try
            {
                // Only the user's own choice moves the keyboard: a run a terminal started opens its terminal unfocused.
                var focus = run.Context.By == "window";
                var (pid, desktop) = await SpawnPlaced(open, run.Context.DesktopId, focus, ct).ConfigureAwait(false);
                opened = new UiActionOpenedWire(pid, open.Cwd, open.Title, open.Placement, desktop);
            }
            catch (OperationCanceledException)
            {
                lock (_gate) run.Opening = false;
                throw;
            }
            catch (Exception ex)
            {
                lock (_gate) run.Opening = false;
                return (null, ex switch
                {
                    ProgramBlockedException blocked => new(blocked.Message, blocked.Reason, "open.argv"),
                    WorkingFolderMissingException gone => new(gone.Message, gone.Reason, "open"),
                    ClaudeAccountNotMountedException account => new(account.Message, account.Reason, "open"),
                    ExecutableNotFoundException => new($"{(open.Argv.Count > 0 ? Path.GetFileName(open.Argv[0]) : "The shell")} is not installed on this host", "not-installed", "open.argv"),
                    PtyHost.PtyHostSpawnUnsureException unsure => new(unsure.Message, PtyHost.PtyHostSpawnUnsureException.Reason, "open"),
                    _ => new("The terminal could not be started", "open-failed", "open"),
                });
            }
        }
        UiActionRunWire wire;
        lock (_gate)
        {
            // Read the terminal already opened inside the lock: a toast-only result racing an open must not erase it.
            run.Result = new UiActionResultWire(toast ?? run.Result?.Toast, tone ?? run.Result?.Tone, opened ?? run.Result?.Opened);
            wire = run.Wire();
        }
        Notify?.Invoke(run, wire);
        return (run, null);
    }

    /// <summary>A terminal of this daemon exited: if it was a run's command, the run ends.</summary>
    internal void OnExited(string processId, int? exitCode)
    {
        Run? run;
        lock (_gate)
        {
            if (!_runOfProcess.TryGetValue(processId, out var id))
            {
                // A spawn in flight may be this process's: keep the exit for it to claim. Only while one is in flight,
                // so the exits of every other terminal on the host are not collected.
                if (_spawning > 0) _earlyExits[processId] = exitCode;
                return;
            }
            if (!_runs.TryGetValue(id, out run) || run.State != RunningState) return;
        }
        // Read before the lock: the screen belongs to the process, and its tail is only wanted for a failure nobody explained.
        string? tail = null;
        if (exitCode != 0 && run.Result is null)
        {
            try { tail = TailOf?.Invoke(processId); }
            catch (Exception) { tail = null; }
        }
        UiActionRunWire wire;
        lock (_gate)
        {
            if (run.State != RunningState) return;
            run.State = exitCode == 0 ? DoneState : FailedState;
            run.ExitCode = exitCode;
            run.EndedAt = Time.GetUtcNow().UtcDateTime;
            if (exitCode != 0 && run.Result is null)
            {
                var how = exitCode is { } code ? $"exit {code}" : "ended, result not known";
                run.Error = LastLine(tail) is { } line ? $"{how}: {line}" : how;
            }
            _runOfProcess.Remove(processId);
            wire = run.Wire();
        }
        run.Ended.TrySetResult();
        Notify?.Invoke(run, wire);
    }

    /// <summary>The last non-empty line of a screen, one line, bounded.</summary>
    internal static string? LastLine(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        foreach (var line in text.Replace("\r", "").Split('\n').Reverse())
            if (UiActionText.OneLine(line, 160) is { } l) return l;
        return null;
    }

    /// <summary>A spawn finished either way; with none left in flight, no early exit can be claimed. Called under the lock.</summary>
    private void EndSpawnLocked()
    {
        if (--_spawning == 0) _earlyExits.Clear();
    }

    /// <summary>Ended runs over the keep window, and the oldest ended ones past the cap, go. A running one never does. Called under the lock.</summary>
    private void Prune()
    {
        var now = Time.GetUtcNow().UtcDateTime;
        foreach (var id in _runs.Values.Where(r => r.EndedAt is { } e && now - e > KeepEnded).Select(r => r.RunId).ToArray())
            _runs.Remove(id);
        while (_runs.Count >= UiActionRules.MaxKeptRuns)
        {
            if (_runs.Values.Where(r => r.State != RunningState).OrderBy(r => r.StartedAt).FirstOrDefault() is not { } oldest) return;
            _runs.Remove(oldest.RunId);
            if (oldest.ProcessId is { } pid) _runOfProcess.Remove(pid);
        }
    }
}
