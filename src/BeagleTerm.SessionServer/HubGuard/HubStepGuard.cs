using System.Text;
using System.Text.RegularExpressions;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.HubGuard;

/// <summary>
/// The hub step guard: on a host whose tman config sets a <c>run-ceiling</c> (tman's own statement that runs there are
/// held small: the fleet's agent hub), an AGENT's build and test steps are judged before they start, whichever agent
/// it is. A heavy step is refused with the host's own advice (the run-ceiling's <c>advice</c>, naming the command); a
/// small one runs under tman's cap in the <c>hub-steps</c> queue; a step the user typed is never judged.
///
/// <para>
/// <b>Why here.</b> A per-agent hook covers one agent: Claude Code's PreToolUse hook sent heavy steps to the fleet,
/// and on 2026-12-18 codex sessions ran raw <c>go test</c> / <c>go vet</c> on the hub at 80-86% CPU and 46-81% CPU
/// stall. Codex runs a hook only after a per-user trust step; opencode and agy have none. The daemon is the one thing
/// under every terminal, and it is what knows an agent from the user (<see cref="AgentProcessDetector"/>), so the rule
/// lives here and every agent gets it with nothing to install or trust.
/// </para>
/// <para>
/// <b>How.</b> Every terminal on such a host gets <see cref="ShimDirName"/> first on PATH (<see cref="ApplyEnvironment"/>):
/// one two-line <c>sh</c> script per tool in <see cref="Tools"/>, written by the daemon (<see cref="EnsureShims"/>), that
/// execs <c>bctl guard run &lt;tool&gt; -- args</c>. bctl finds the tool on PATH past the shims and asks
/// <see cref="Method"/>; the daemon walks the asker's parents up to itself (<see cref="Above"/>), reads the
/// override from the asker's own environment (<see cref="HubOk"/>), and answers what to exec or why not
/// (<see cref="Decide"/>). bctl decides nothing: it execs the answer, prints the refusal, or, when no daemon answers,
/// runs the tool (a broken guard must never stop a terminal).
/// </para>
/// <para>
/// <b>Once.</b> The next tool on PATH (<c>real</c>) may be tman's own shim, which looks the tool up from the front of PATH
/// and so hands the step back here. So a capped step is <c>tman run</c> of the tool itself (<c>bare</c>), and a step that
/// already runs under a <c>tman run</c> is not wrapped again. (2026-12-28: one <c>go vet .</c> became 17 nested runs.)
/// </para>
/// <para>
/// <b>Who.</b> A step with an agent process (<see cref="AgentProcessDetector.Match"/>) among its parents, below this
/// daemon, is the agent's: an agent in any terminal, window-started or not, and the shell it runs a command in. A step
/// the user typed at a terminal's shell has no agent above it and runs as it is. The walk stops at the daemon, so an
/// agent that happened to start the daemon is not above every terminal.
/// </para>
/// <para>
/// <b>What.</b> The weights are the hub policy the PreToolUse hook applied (dev-setup's fleet-offload-hook), for the tools
/// a PATH lookup can catch: one test file, or up to three named Go packages, is small; a suite, a build of a project,
/// <c>make</c>, <c>cargo</c> and <c>dotnet</c> builds and tests are heavy; anything that is not a build or a test
/// (<c>go env</c>, <c>npm install</c>, <c>pnpm dev</c>, <c>--version</c>) is not a step. <c>FLEET_HUB_OK=1</c> (the
/// run-ceiling's <c>override-env</c>, the variable tman lifts its ceiling for) lets a step that needs this machine run.
/// </para>
/// <para>
/// <b>Limits, stated.</b> It is a guard against an agent's ordinary command line, not a sandbox: an absolute path
/// (<c>/usr/local/go/bin/go</c>), <c>python -m pytest</c> or a tool not in <see cref="Tools"/> passes it, and the pid an
/// asker names is its own claim. tman's run-ceiling still holds every run on the host to its cap. Off with
/// <c>BEAGLE_HUB_GUARD=off</c> in the daemon's environment or a session's; <c>on</c> turns it on without a run-ceiling.
/// </para>
/// </summary>
internal static class HubStepGuard
{
    public const string Method = "guard.check";
    public const string OptOutVar = "BEAGLE_HUB_GUARD";
    /// <summary>The shim directory, as the terminal was given it: bctl looks for the real tool past it.</summary>
    public const string DirVar = "BEAGLE_HUB_GUARD_DIR";
    public const string ShimDirName = "hub-guard";
    /// <summary>The exit status bctl gives a refused step: "found, but not run".</summary>
    public const int RefusedExitCode = 126;
    public const string HubStepsQueue = "hub-steps";

    /// <summary>The tools a terminal's PATH sends through the guard.</summary>
    public static readonly IReadOnlyList<string> Tools = ["go", "dotnet", "npm", "pnpm", "yarn", "bun", "cargo", "pytest", "py.test", "make"];

    internal enum Weight { NotAStep, Small, Heavy }

    // ---- the host: is it one whose runs are held small? ------------------------------------------------------------

    /// <summary>What the guard reads from tman's machine config: the run-ceiling's override and advice, and the queue.</summary>
    internal sealed record TmanConfig(string? OverrideEnv, string? Advice, bool HasHubSteps)
    {
        private static readonly Regex Ceiling = new(@"^[ \t]*run-ceiling\b[^\n{]*\{(?<body>[^\n]*)\}", RegexOptions.Multiline);
        private static readonly Regex HubSteps = new(@"^[ \t]*queue[ \t]+""hub-steps""", RegexOptions.Multiline);
        private static readonly Regex Override = new(@"(?:^|[;{\s])override-env[ \t]+""(?<v>[^""\\]*)""");
        private static readonly Regex AdviceText = new(@"(?:^|[;{\s])advice[ \t]+""(?<v>(?:[^""\\]|\\.)*)""");

        /// <summary>The config's guard settings, or null when it sets no run-ceiling (the host is not held small).</summary>
        public static TmanConfig? Parse(string? text)
        {
            if (string.IsNullOrEmpty(text) || Ceiling.Match(text) is not { Success: true } m) return null;
            var body = m.Groups["body"].Value;
            // the variable tman itself lifts the ceiling for: the same word lets a step past the guard; none named, none does
            var overrideEnv = Override.Match(body) is { Success: true } o && o.Groups["v"].Value.Length > 0 ? o.Groups["v"].Value : null;
            var advice = AdviceText.Match(body) is { Success: true } a ? Regex.Unescape(a.Groups["v"].Value) : null;
            return new TmanConfig(overrideEnv, advice, HubSteps.IsMatch(text));
        }

        /// <summary>This host's tman machine config (<c>$TMAN_HOME/tman.kdl</c>, else <c>~/.tman/tman.kdl</c>), parsed.</summary>
        public static TmanConfig? Read(Func<string, string?>? getenv = null)
        {
            getenv ??= Environment.GetEnvironmentVariable;
            var home = getenv("TMAN_HOME") is { Length: > 0 } t ? t
                : Path.Combine(getenv("HOME") is { Length: > 0 } h ? h : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".tman");
            try
            {
                var path = Path.Combine(home, "tman.kdl");
                var info = new FileInfo(path);
                if (!info.Exists || info.Length > 1024 * 1024) return null;
                return Parse(File.ReadAllText(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    /// <summary>On where tman holds runs small, unless the daemon's <see cref="OptOutVar"/> says off (or on).</summary>
    internal static bool Enabled(TmanConfig? config, string? daemonSays) => daemonSays?.Trim().ToLowerInvariant() switch
    {
        "off" => false,
        "on" => true,
        _ => config is not null,
    };

    // ---- the step: what does this command line weigh? --------------------------------------------------------------

    private static readonly HashSet<string> NotAStepArgs = ["--version", "-v", "-V", "version", "--help", "-h", "help", "--info"];
    private static readonly HashSet<string> GoSteps = ["test", "vet", "build", "install"];
    /// <summary>go flags that take the next argument as their value (so it is not read as a package).</summary>
    private static readonly HashSet<string> GoValued =
    [
        "-run", "-skip", "-tags", "-count", "-timeout", "-p", "-o", "-ldflags", "-gcflags", "-asmflags", "-coverprofile",
        "-coverpkg", "-covermode", "-bench", "-benchtime", "-cpu", "-parallel", "-exec", "-mod", "-C", "-modfile",
        "-overlay", "-pkgdir", "-toolexec", "-vettool", "-memprofile", "-cpuprofile", "-blockprofile", "-mutexprofile",
        "-outputdir", "-trace", "-fuzz", "-fuzztime", "-list", "-shuffle", "-json", "-buildmode", "-compiler", "-installsuffix",
    ];
    private static readonly HashSet<string> DotnetSteps = ["build", "test", "publish", "pack", "msbuild"];
    private static readonly HashSet<string> CargoSteps = ["build", "test", "check", "clippy", "bench", "b", "t", "c"];
    private static readonly HashSet<string> PmValued = ["--filter", "-F", "-C", "--dir", "--prefix", "--workspace", "-w", "--cwd"];
    private static readonly string[] HeavyScripts =
        ["test", "build", "typecheck", "type-check", "tsc", "lint", "check", "e2e", "ci", "integration", "coverage", "verify", "validate", "compile", "bundle"];
    private static readonly Regex TestFile = new(
        @"(\.(test|spec)\.[cm]?[jt]sx?|_test\.go|(^|/)test_[^/]*\.py|_test\.py|\.py::\S+|\.(test|spec)\.(svelte|vue))$");
    private static readonly Regex PyTestTarget = new(@"\.py(::\S+)?$");

    /// <summary>How heavy <paramref name="tool"/> run with <paramref name="args"/> is, by the hub policy.</summary>
    internal static Weight Classify(string tool, IReadOnlyList<string> args)
    {
        if (args.Count > 0 && NotAStepArgs.Contains(args[0])) return Weight.NotAStep;
        switch (tool)
        {
            case "go":
            {
                if (args.Count == 0 || !GoSteps.Contains(args[0])) return Weight.NotAStep;
                var packages = new List<string>();
                for (var i = 1; i < args.Count; i++)
                {
                    var a = args[i];
                    if (a == "--") break;
                    if (a.StartsWith('-')) { if (!a.Contains('=') && GoValued.Contains(a)) i++; continue; }
                    packages.Add(a);
                }
                return packages.Any(p => p.Contains("...")) || packages.Count > 3 ? Weight.Heavy : Weight.Small;
            }
            case "dotnet":
                return args.Count > 0 && DotnetSteps.Contains(args[0]) ? Weight.Heavy : Weight.NotAStep;
            case "cargo":
                return args.Count > 0 && CargoSteps.Contains(args[0]) ? Weight.Heavy : Weight.NotAStep;
            case "make":
                return args.Any(a => a is "-n" or "--dry-run" or "--just-print" or "--recon" or "-q" or "--question") ? Weight.NotAStep : Weight.Heavy;
            case "pytest" or "py.test":
            {
                var targets = args.Where(a => !a.StartsWith('-')).ToList();
                return targets.Count == 1 && PyTestTarget.IsMatch(targets[0]) ? Weight.Small : Weight.Heavy;
            }
            case "npm" or "pnpm" or "yarn" or "bun":
            {
                var i = 0;
                while (i < args.Count && args[i].StartsWith('-')) i += PmValued.Contains(args[i]) && !args[i].Contains('=') ? 2 : 1;
                if (i >= args.Count) return Weight.NotAStep;
                var script = args[i];
                if (script is "run" or "run-script") { i++; if (i >= args.Count) return Weight.NotAStep; script = args[i]; }
                if (script is "t") script = "test";
                if (!HeavyScripts.Any(h => script == h || script.StartsWith(h + ":", StringComparison.Ordinal) || script.StartsWith(h + "-", StringComparison.Ordinal)))
                    return Weight.NotAStep;
                if (script.StartsWith("test", StringComparison.Ordinal))
                {
                    var files = args.Skip(i + 1).Where(a => !a.StartsWith('-') && a != "--").ToList();
                    if (files.Count == 1 && TestFile.IsMatch(files[0])) return Weight.Small;
                }
                return Weight.Heavy;
            }
            default:
                return Weight.NotAStep;
        }
    }

    // ---- who asked: the agent above the step, if any ---------------------------------------------------------------

    /// <param name="Agent">The nearest agent above the step, or null: the user typed it.</param>
    /// <param name="InTmanRun">Whether the step is already inside a <c>tman run</c>: one its agent started, or, with no
    /// agent, one in its terminal. A run that holds the agent itself does not count.</param>
    internal readonly record struct StepParents(string? Agent, bool InTmanRun);

    /// <summary>
    /// What stands between <paramref name="asker"/> and the daemon (<paramref name="daemonPid"/>); nothing when the asker is
    /// not in one of this daemon's terminals at all (not this daemon's to judge).
    /// </summary>
    internal static StepParents Above(int asker, int daemonPid, Func<int, AgentProcessDetector.ProcInfo?> lookup)
    {
        string? agent = null;
        var inTmanRun = false;
        var pid = lookup(asker)?.ParentPid ?? 0;
        for (var i = 0; i < 64 && pid > 1; i++)
        {
            if (pid == daemonPid) return new StepParents(agent, inTmanRun);
            if (lookup(pid) is not { } p) return default;
            if (agent is null)
            {
                agent = AgentProcessDetector.Match(p);
                inTmanRun |= IsTmanRun(p);
            }
            pid = p.ParentPid;
        }
        return default;
    }

    private static bool IsTmanRun(AgentProcessDetector.ProcInfo p) =>
        Path.GetFileName(p.Name) == "tman" && p.Args.Count > 0 && p.Args[0] == "run";

    /// <summary>One process of this host from <c>/proc</c> (its name as argv[0] names it, and its arguments), or null.</summary>
    internal static AgentProcessDetector.ProcInfo? ReadProc(int pid, string root = "/proc")
    {
        try
        {
            var dir = Path.Combine(root, pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var stat = File.ReadAllBytes(Path.Combine(dir, "stat"));
            if (AgentProcessDetector.ParseStat(stat) is not { } st) return null;
            var comm = Encoding.UTF8.GetString(stat, st.CommStart, st.CommLength);
            var args = File.ReadAllText(Path.Combine(dir, "cmdline")).Split('\0', StringSplitOptions.RemoveEmptyEntries);
            return new AgentProcessDetector.ProcInfo(pid, st.ParentPid, args.Length > 0 ? args[0] : comm, args.Length > 1 ? args[1..] : []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The environment <paramref name="pid"/> was started with (<c>/proc/&lt;pid&gt;/environ</c>); empty when unreadable.</summary>
    internal static IReadOnlyDictionary<string, string> ReadEnviron(int pid, string root = "/proc")
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var path = Path.Combine(root, pid.ToString(System.Globalization.CultureInfo.InvariantCulture), "environ");
            foreach (var entry in File.ReadAllText(path).Split('\0', StringSplitOptions.RemoveEmptyEntries))
                if (entry.IndexOf('=') is var eq and > 0) env[entry[..eq]] = entry[(eq + 1)..];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return env;
    }

    /// <summary>Whether the asker's own environment carries the run-ceiling's override variable as <c>1</c>.</summary>
    internal static bool HubOk(IReadOnlyDictionary<string, string> environ, string? overrideEnv) =>
        overrideEnv is { Length: > 0 } && environ.TryGetValue(overrideEnv, out var v) && v.Trim() == "1";

    // ---- the answer ------------------------------------------------------------------------------------------------

    /// <param name="Action"><c>run</c> (exec as it is), <c>capped</c> (exec under tman's cap) or <c>refuse</c>.</param>
    /// <param name="Exec">What bctl execs; null for a refusal.</param>
    /// <param name="Message">Why a step was refused, for the agent to read; null otherwise.</param>
    internal sealed record Decision(string Action, IReadOnlyList<string>? Exec, string? Message);

    /// <summary>
    /// What <paramref name="tool"/> run with <paramref name="args"/> does: an agent's heavy step is refused with the host's
    /// advice, its small step runs under <paramref name="tman"/>'s cap, and anything else (the user's step, an overridden
    /// one, one that is not a step) runs as it is. "As it is" is <paramref name="real"/>, the next tool on PATH, which may
    /// be tman's shim; under a <c>tman run</c>, this one or one already there (<paramref name="inTmanRun"/>), it is
    /// <paramref name="bare"/>, the tool itself (null from an older bctl: <paramref name="real"/>).
    /// </summary>
    internal static Decision Decide(string tool, string real, IReadOnlyList<string> args, string? tman, string? agent, bool hubOk,
        TmanConfig config, string? bare = null, bool inTmanRun = false)
    {
        bare ??= real;
        var asIs = new Decision("run", [inTmanRun ? bare : real, .. args], null);
        if (agent is null || hubOk) return asIs;
        switch (Classify(tool, args))
        {
            case Weight.Heavy:
                return new Decision("refuse", null, RefusalText(tool, args, agent, config));
            case Weight.Small when tman is { Length: > 0 } && !inTmanRun:
                string[] queue = config.HasHubSteps ? ["--queue", HubStepsQueue] : ["--no-queue"];
                return new Decision("capped", [tman, "run", .. queue, "--", bare, .. args], null);
            default:
                return asIs;
        }
    }

    private static string RefusalText(string tool, IReadOnlyList<string> args, string agent, TmanConfig config)
    {
        var line = string.Join(' ', new[] { tool }.Concat(args).Select(Quote));
        var advice = config.Advice is { Length: > 0 } a
            ? a.Contains("<command>", StringComparison.Ordinal) ? a.Replace("<command>", line, StringComparison.Ordinal) : $"{a}: {line}"
            : $"run it on another machine: {line}";
        return $"`{line}` is a heavy build or test step, and this host keeps its agents' heavy steps off it ({agent} started this one). "
             + advice + (config.OverrideEnv is { Length: > 0 } o
                 ? $"\nA step that needs this machine itself (its GUI, a local daemon, a device): prefix {o}=1 and say why. " : "\n")
             + "(BeagleTerm's hub step guard; a step you type at a terminal's prompt is never judged.)";
    }

    /// <summary>An argument as a shell reads it inside the advice's single quotes: double-quoted when it needs quoting.</summary>
    private static string Quote(string a) =>
        a.Length > 0 && a.All(c => char.IsAsciiLetterOrDigit(c) || "-_./:=+,@%^".Contains(c))
            ? a
            : "\"" + a.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("$", "\\$").Replace("`", "\\`") + "\"";

    // ---- the PATH half ---------------------------------------------------------------------------------------------

    private static readonly Lock s_shimLock = new();

    /// <summary>
    /// Writes one shim per tool into <c>&lt;root&gt;/hub-guard</c>, each <c>exec</c>ing <paramref name="bctl"/>
    /// <c>guard run</c>; a shim whose text is already right is left alone, and a changed one is replaced whole (temp
    /// file, then rename). Returns the directory, or null when it cannot be written (no guard then; logged).
    /// </summary>
    internal static string? EnsureShims(string root, string bctl)
    {
        if (OperatingSystem.IsWindows()) return null;
        var dir = Path.Combine(root, ShimDirName);
        lock (s_shimLock)
        {
            try
            {
                Directory.CreateDirectory(dir);
                foreach (var tool in Tools)
                {
                    var path = Path.Combine(dir, tool);
                    var text = ShimText(tool, bctl);
                    if (File.Exists(path) && File.ReadAllText(path) == text) continue;
                    var tmp = $"{path}.tmp{Environment.ProcessId}";
                    File.WriteAllText(tmp, text);
                    File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                    SharedFile.Replace(tmp, path);
                }
                return dir;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ServerLog.Log($"hub step guard: cannot write its shims in {dir} ({ex.GetType().Name}: {ex.Message}); terminals start without it");
                return null;
            }
        }
    }

    internal static string ShimText(string tool, string bctl) =>
        "#!/bin/sh\n"
        + "# BeagleTerm's hub step guard (HubStepGuard): the session server judges an agent's build and test steps here.\n"
        + $"exec '{bctl.Replace("'", "'\\''")}' guard run '{tool}' -- \"$@\"\n";

    /// <summary>
    /// Puts the shim directory first on a terminal's PATH and names it in <see cref="DirVar"/>, where the guard is on
    /// (<see cref="Enabled"/>), the session did not say <c>BEAGLE_HUB_GUARD=off</c>, and bctl is there to answer.
    /// </summary>
    internal static void ApplyEnvironment(Dictionary<string, string> env, IReadOnlyDictionary<string, string?>? overlay, string? bctl,
        string? shimRoot, TmanConfig? config, string? daemonSays)
    {
        if (OperatingSystem.IsWindows() || string.IsNullOrEmpty(bctl) || string.IsNullOrEmpty(shimRoot)) return;
        if (!Enabled(config, daemonSays)) return;
        if (overlay is not null && overlay.TryGetValue(OptOutVar, out var session)
            && string.Equals(session?.Trim(), "off", StringComparison.OrdinalIgnoreCase)) return;
        if (EnsureShims(shimRoot, bctl) is not { } dir) return;
        FakeTmuxEnvironment.PrependPath(env, dir);
        env[DirVar] = dir;
    }

    /// <summary><see cref="ApplyEnvironment"/> for a real terminal: this host's tman config, bctl in the tool directory.</summary>
    internal static void ApplyEnvironment(Dictionary<string, string> env, IReadOnlyDictionary<string, string?>? overlay, string? toolDir)
    {
        if (OperatingSystem.IsWindows() || string.IsNullOrEmpty(toolDir)) return;
        var bctl = Path.Combine(toolDir, CliTool.FileName);
        if (!File.Exists(bctl)) return;
        ApplyEnvironment(env, overlay, bctl, ShimRoot, TmanConfig.Read(), Environment.GetEnvironmentVariable(OptOutVar));
    }

    /// <summary>
    /// Where the daemon writes its shims, set by the real daemon (<c>Program</c>: this instance's data directory). Null
    /// (a test daemon, the GUI) gives no terminal the guard: a test must never read the developer's tman config or write
    /// into their data directory.
    /// </summary>
    internal static string? ShimRoot
    {
        get => Volatile.Read(ref s_shimRoot);
        set => Volatile.Write(ref s_shimRoot, value);
    }
    private static string? s_shimRoot;
}
