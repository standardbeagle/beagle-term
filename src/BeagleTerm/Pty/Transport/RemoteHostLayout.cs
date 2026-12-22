using System.Collections.Concurrent;
using BeagleTerm.Utilities;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Where ONE instance's session server lives on a WSL distro or SSH host: its install directory,
/// socket directory, pid file, deploy lock, startup log, and the environment that tells the daemon
/// which instance it is. The one owner of the remote layout; every host script is built from it.
///
/// <para>
/// <b>An instance is isolated on the host as well as on this machine.</b> Remote daemons used to
/// be "always the default instance", so the installed app and every dev build deployed into one
/// <c>~/.beagle-term</c>, bound one socket and contended for one deploy lock: each saw the other's
/// daemon as a different build and asked to replace it, and a declined (or unanswered) question
/// left one of them running on the other's server. Instance isolation is both halves or neither
/// (<see cref="BeagleTermPaths"/>), and a host is just another place the halves live.
/// </para>
/// <para>
/// The DEFAULT instance keeps exactly the historical layout — <c>~/.beagle-term</c>,
/// <c>$XDG_RUNTIME_DIR/beagle-term</c> (else <c>/tmp/beagle-term-&lt;user&gt;</c>),
/// <c>~/.beagle-term.deploy.lock</c> — so an installed app upgrades onto the daemon it already
/// runs. A named one gets <c>~/.beagle-term-&lt;name&gt;</c>, a <c>-&lt;name&gt;</c> socket
/// directory (the rule <see cref="SocketPathBuilder"/> applies inside the daemon), its own lock,
/// version marker and pid file; the daemon is launched with <c>BEAGLETERM_INSTANCE</c>, so its
/// own socket, data directory and transcripts are scoped by the same name.
/// </para>
/// </summary>
internal sealed class RemoteHostLayout
{
    private static readonly AsyncLocal<RemoteHostLayout?> TestOverride = new();
    private static readonly ConcurrentDictionary<string, RemoteHostLayout> Cache = new(StringComparer.Ordinal);

    /// <summary>The socket file name the daemon binds when the path fits (<c>SessionServer</c>'s).</summary>
    internal const string SocketName = "session-server";

    /// <summary>The historical install directory: the default instance's, unchanged.</summary>
    internal const string DefaultServerDirName = BeagleTermPaths.DefaultServerDirName;

    private RemoteHostLayout(string instance)
    {
        Instance = instance;
        IsDefault = string.Equals(instance, BeagleTermPaths.DefaultInstance, StringComparison.Ordinal);
        ServerDirName = BeagleTermPaths.ServerDirNameFor(instance);
        SocketPathPrologue = BuildSocketPathPrologue(instance);
    }

    /// <summary>This GUI process's layout: the instance it runs as (or a test's override).</summary>
    public static RemoteHostLayout Current => TestOverride.Value ?? For(BeagleTermPaths.InstanceName);

    /// <summary>The layout of <paramref name="instance"/>, normalised the way every path component is.</summary>
    public static RemoteHostLayout For(string? instance)
    {
        var name = BeagleTermPaths.Normalize(instance);
        return Cache.GetOrAdd(name, static n => new RemoteHostLayout(n));
    }

    /// <summary>
    /// Makes <see cref="Current"/> answer for <paramref name="instance"/> in this async flow only,
    /// until disposed. Lets a test build a named instance's scripts without setting the
    /// process-wide <c>BEAGLETERM_INSTANCE</c> (which would race every parallel test).
    /// </summary>
    internal static IDisposable UseForTest(string? instance)
    {
        var previous = TestOverride.Value;
        TestOverride.Value = For(instance);
        return new Restore(previous);
    }

    private sealed class Restore(RemoteHostLayout? previous) : IDisposable
    {
        public void Dispose() => TestOverride.Value = previous;
    }

    /// <summary>The normalised instance name (<c>[a-z0-9._-]</c>, so safe unquoted in a script).</summary>
    public string Instance { get; }

    /// <summary>True for the shared default instance, which keeps the historical paths.</summary>
    public bool IsDefault { get; }

    /// <summary><c>.beagle-term</c>, or <c>.beagle-term-&lt;instance&gt;</c>: the install directory under <c>~</c>.</summary>
    public string ServerDirName { get; }

    /// <summary>
    /// Shell prologue that resolves this instance's socket directory and socket path into
    /// <c>$_BD</c> and <c>$SOCK</c>. Mirrors <see cref="SocketPathBuilder.Build"/> as the daemon
    /// runs it for this instance, including what it does when the path would not fit in
    /// <c>sun_path</c>: the socket NAME becomes a digest of itself, and a named instance whose
    /// suffix still does not fit has the suffix compacted to a digest too. The digests are
    /// computed here, on this side, so the host needs no hashing tool — only its own
    /// <c>$XDG_RUNTIME_DIR</c> and user name are the host's to supply.
    /// </summary>
    public string SocketPathPrologue { get; }

    /// <summary>Sets <c>$_LOCK</c> to this instance's deploy lock (beside, never inside, the install directory).</summary>
    public string DeployLockPathScript => $"_LOCK=\"$HOME/{ServerDirName}.deploy.lock\"";

    /// <summary>
    /// The daemon's own log on the host, <c>$HOME/&lt;ServerDirName&gt;/server.log</c> (a shell
    /// expression; use it double-quoted) — the path the daemon computes for itself
    /// (<c>ServerLog</c>, from the same <see cref="BeagleTermPaths.ServerDirNameFor"/>). A named
    /// instance's used to be <c>~/.beagle-term/server-&lt;name&gt;.log</c>, inside the DEFAULT
    /// instance's directory, which the default instance's WSL redeploy replaced whole.
    /// </summary>
    public string ServerLogPath => $"$HOME/{ServerDirName}/{BeagleTermPaths.ServerLogFileName}";

    /// <summary>
    /// Where an upgrade unpacks and verifies the new payload (<see cref="StagedDeploy"/>): a SIBLING
    /// of the install directory under <c>~</c>, so the swap is a rename on one filesystem, and named
    /// for the deploy lock's token, so two deployers can never share one. Prefixed by
    /// <see cref="ServerDirName"/> plus a dot, which no other instance's directory starts with
    /// (<c>.beagle-term.</c> is not a prefix of <c>.beagle-term-dev.</c>).
    /// </summary>
    public string StagingDirName(string token) => $"{ServerDirName}.staging-{DeployLockOwner.Sanitize(token)}";

    /// <summary>Where the swap moves the running install aside until the new one is in place.</summary>
    public string PreviousDirName(string token) => $"{ServerDirName}.previous-{DeployLockOwner.Sanitize(token)}";

    /// <summary>An SSH deploy's payload upload, beside (never inside) the install directory.</summary>
    public string UploadFileName(string token) => $"{ServerDirName}.upload-{DeployLockOwner.Sanitize(token)}.tar.gz";

    /// <summary>Shell globs (relative to <c>$HOME</c>, unquoted) for this instance's staging, previous and upload leftovers.</summary>
    public string StagingDirGlob => $"{ServerDirName}.staging-*";

    /// <inheritdoc cref="StagingDirGlob"/>
    public string PreviousDirGlob => $"{ServerDirName}.previous-*";

    /// <inheritdoc cref="StagingDirGlob"/>
    public string UploadFileGlob => $"{ServerDirName}.upload-*.tar.gz";

    /// <summary>The daemon's captured startup output (a shell expression; use it double-quoted).</summary>
    public string DaemonLogPath => RemoteConnectionBase.DaemonLogPathFor(Instance);

    /// <summary>
    /// Prefixes a daemon command line (<c>--daemon</c> or <c>--attach</c>) with the instance it
    /// belongs to. Both ends need it: the daemon binds its socket under the instance's directory,
    /// and an <c>--attach</c> relay computes that same path to reach it. Pinned even for the
    /// default instance, so a <c>BEAGLETERM_INSTANCE</c> left in a host's login profile cannot move
    /// a daemon out from under the GUI that started it. <c>env</c>, not an assignment prefix:
    /// the command also runs after <c>nohup</c>, and under a user's login shell (fish has no
    /// <c>VAR=x cmd</c> before 3.1).
    /// <para>
    /// The same prefix carries <see cref="MallocArenaMax"/>. glibc gives every thread that
    /// contends on malloc an arena of its own (up to 8 per core), and the daemon's thread pool,
    /// PTY read loops and PowerShell pipelines made 25-56 MB of mostly-empty arenas on a measured
    /// host. Two arenas cost nothing measurable in throughput for a few-client daemon. Both ends
    /// get it: the <c>--attach</c> relay is a .NET process with its own thread pool too. musl
    /// ignores the variable.
    /// </para>
    /// <para>
    /// And <see cref="DaemonLaunchEnvironment.DisableDebugger"/>: no managed debugger attaches to a
    /// deployed daemon, and the runtime's <c>clr-debug-pipe-*</c> FIFOs are left in the host's temp
    /// directory by every kill (3035 runtime leftovers on one test distro made <c>ls /tmp</c> take
    /// 16s). The diagnostics IPC socket stays on, for <c>dotnet-dump</c>/<c>dotnet-stack</c>; the start
    /// script launches the daemon with it in the private runtime temp directory, where the daemon sweeps
    /// its leftovers (<see cref="RemoteConnectionBase.RuntimeTempLaunchScript"/>). The daemon removes the variable from its own environment
    /// at startup, so the user's shells and their programs never inherit it.
    /// </para>
    /// <para>
    /// A relay (the default) also runs without cultures (<see cref="GlobalizationFallback.RelayWord"/>),
    /// so it starts on a host with no ICU. The daemon's words depend on the host and are in
    /// <c>$_GENV</c>: pass <paramref name="daemon"/> only in a script that ran
    /// <see cref="HostIcu.LaunchWordsScript"/> first.
    /// </para>
    /// </summary>
    public string WithInstance(string command, bool daemon = false) =>
        WithInstance(command, Environment.GetEnvironmentVariable(MinimalShells.Variable), daemon);

    /// <summary>
    /// <see cref="WithInstance(string)"/> with this GUI's <see cref="MinimalShells.Variable"/> passed in.
    /// An E2E backend's remote daemons start their shells minimal too, so a WSL or SSH fixture's
    /// <c>~/.bashrc</c> is no more part of a run than the local box's profile; the daemon itself
    /// still ignores it on the default instance, and so does this prefix.
    /// </summary>
    internal string WithInstance(string command, string? minimalShellsFlag, bool daemon = false)
    {
        var minimal = MinimalShells.LaunchAssignment(minimalShellsFlag, IsDefault) is { } m ? m + " " : "";
        var globalization = daemon ? "$_GENV" : GlobalizationFallback.RelayWord;
        return $"env {BeagleTermPaths.InstanceVariable}={Instance} {MallocArenaMax} {DaemonLaunchEnvironment.DisableDebugger} " +
               $"{globalization} {minimal}{command}";
    }

    /// <summary>
    /// The working directory every remote daemon and relay is launched in: <c>/</c>, outside every user project
    /// (<see cref="LaunchDirectory.ForDaemon"/>, which says why). An SSH exec channel and a WSL shell start in
    /// <c>~</c>, and a daemon launched from there kept <c>~</c> for life — where a tool that claims same-named
    /// processes by working directory found it and stopped it. Every path these commands name is
    /// <c>~</c>-anchored or absolute, so nothing they run reads the directory they start in.
    /// </summary>
    public const string NeutralDirectory = "/";

    /// <summary>
    /// <paramref name="command"/>, run from <see cref="NeutralDirectory"/>. <c>cd /;</c> rather than <c>&amp;&amp;</c>:
    /// the relays run under the user's login shell, and fish before 3.0 has no <c>&amp;&amp;</c>.
    /// </summary>
    public static string FromNeutralDirectory(string command) => $"cd {NeutralDirectory}; {command}";

    /// <summary>The glibc arena cap every remote daemon and relay is launched with.</summary>
    public const string MallocArenaMax = "MALLOC_ARENA_MAX=2";

    /// <summary>
    /// Stops THIS instance's daemons that have no pid file. Matched on the install directory, so a
    /// pattern for one instance never matches another's daemon (<c>.beagle-term/</c> is not a
    /// substring of <c>.beagle-term-dev/</c>), and in the bracket form (<c>[.]beagle-term/…</c>):
    /// the daemon's cmdline has a literal dot there, this shell's own cmdline has <c>]</c>, so the
    /// pattern can never match the shell running it.
    /// <para>
    /// Then it waits until no such daemon is left (<c>pgrep</c> with the SAME bracket patterns, so
    /// the wait cannot find this shell either), in 50ms steps for at most 2s, rather than a fixed
    /// 0.3s: a daemon shutting down deletes its socket path on the way out, and one still exiting
    /// when its successor binds would unlink the new socket. As with
    /// <see cref="RemoteConnectionBase.AwaitPidExitScript"/>, a zombie does not count (its
    /// <c>cmdline</c> is empty, so <c>pgrep -f</c> cannot match it), and a daemon that ignores
    /// SIGTERM costs the cap, never a hang. No <c>pgrep</c> on the host: no wait.
    /// </para>
    /// </summary>
    public string KillOrphanDaemonsScript
    {
        get
        {
            var dir = BracketDots(ServerDirName.TrimStart('.'));
            var server = $"'[.]{dir}/workspace-server --daemon'";
            var dll = $"'[.]{dir}/BeagleTerm[.]SessionServer[.]dll --daemon'";
            return
                $"pkill -f {server} 2>/dev/null; " +
                $"pkill -f {dll} 2>/dev/null; " +
                "_w=0; while [ $_w -lt 40 ] && " +
                $"{{ pgrep -f {server} >/dev/null 2>&1 || pgrep -f {dll} >/dev/null 2>&1; }}; " +
                "do sleep 0.05; _w=$((_w+1)); done; exit 0";
        }
    }

    /// <summary>Prefix of the line <see cref="ReportAndKillOrphanDaemonsScript"/> prints first.</summary>
    internal const string OrphansMarker = "ORPHANS=";

    /// <summary>
    /// <see cref="KillOrphanDaemonsScript"/>, preceded by one line naming what it is about to stop
    /// (<c>ORPHANS=&lt;pids&gt;</c>, empty when nothing), so the GUI can log it. Found with
    /// <c>pgrep -f</c> and the SAME instance-scoped bracket patterns, so the report can neither
    /// name this shell nor another instance's daemon. Must run as a command of its own: a script
    /// that ALSO starts a daemon carries the daemon's command line, unbracketed.
    /// </summary>
    public string ReportAndKillOrphanDaemonsScript
    {
        get
        {
            var dir = BracketDots(ServerDirName.TrimStart('.'));
            var server = $"'[.]{dir}/workspace-server --daemon'";
            var dll = $"'[.]{dir}/BeagleTerm[.]SessionServer[.]dll --daemon'";
            return
                $"echo \"{OrphansMarker}$(echo $(pgrep -f {server} 2>/dev/null) $(pgrep -f {dll} 2>/dev/null))\"; " +
                KillOrphanDaemonsScript;
        }
    }

    /// <summary>The pids an <see cref="ReportAndKillOrphanDaemonsScript"/> run reported, or empty.</summary>
    internal static string ReportedOrphans(string? output)
    {
        if (string.IsNullOrEmpty(output)) return "";
        foreach (var line in output.Split('\n'))
        {
            var t = line.Trim();
            if (t.StartsWith(OrphansMarker, StringComparison.Ordinal)) return t[OrphansMarker.Length..].Trim();
        }
        return "";
    }

    private static string BracketDots(string value) => value.Replace(".", "[.]", StringComparison.Ordinal);

    /// <summary>
    /// The host's half of <see cref="SocketPathBuilder.Build"/> and <see cref="PathSettings"/>, in sh:
    /// <list type="number">
    /// <item>A runtime root from <c>BEAGLE_RUNTIME_DIR</c>, else the last <c>runtime =</c> line of
    /// <c>${BEAGLE_PATHS_FILE:-~/.config/beagleterm/paths.conf}</c> — the host's own file, since the
    /// daemon reads that one. Used as given, the instance one level down, never fallen back from.</item>
    /// <item>Otherwise <c>$XDG_RUNTIME_DIR/beagle-term{suffix}</c> when that directory exists, else <c>${TMPDIR:-/tmp}/beagle-term-&lt;user&gt;{suffix}</c>
    /// (the daemon's <c>Path.GetTempPath()</c> honours <c>TMPDIR</c>; this used to say <c>/tmp</c>).</item>
    /// <item>The digest socket name, the compact instance directory, then the <c>bt-&lt;8 hex&gt;</c>
    /// short folder, whose digest is over the HOST's user name and so is computed there with
    /// <c>sha256sum</c> (coreutils, on every host this deploys to) — the only hashing the host does.</item>
    /// </list>
    /// </summary>
    private static string BuildSocketPathPrologue(string instance)
    {
        var suffix = SocketPathBuilder.InstanceSuffixFor(instance);
        var compact = SocketPathBuilder.CompactInstanceSuffixFor(instance);
        var shortName = SocketPathBuilder.ShortSocketName(SocketName);
        var max = SocketPathBuilder.MaxSocketPathBytes;
        var runtimeVar = PathSettings.InfoFor(PathSetting.Runtime).Variable;
        var fits = $"[ ${{#SOCK}} -le {max} ]";

        // Configured root: default instance in the root itself, a named one in <root>/<name>.
        var configured =
            $"_BD=\"$_RT{(suffix.Length == 0 ? "" : "/" + suffix[1..])}\"; " +
            $"SOCK=\"$_BD/{SocketName}.sock\"; " +
            $"{fits} || SOCK=\"$_BD/{shortName}.sock\"" +
            (suffix.Length == 0 ? "" :
                $"; {fits} || {{ _BD=\"$_RT/{compact[1..]}\"; SOCK=\"$_BD/{shortName}.sock\"; }}");

        // $_X is XDG_RUNTIME_DIR only when that directory EXISTS — SocketPathBuilder.CurrentInputs'
        // rule, and bctl's. A bare "is it set" test disagreed with the daemon wherever the
        // variable names a directory that is not there yet: WSL exports
        // XDG_RUNTIME_DIR=/mnt/wslg/runtime-dir before WSLg has mounted it, so on a freshly booted
        // distro the daemon bound /tmp/beagle-term-<user>-<instance> while the start script watched
        // the WSLg path, decided the daemon "never bound its socket" and stopped it.
        //
        // The rule is decided once, by the daemon, at its start, and WSLg's directory can appear
        // seconds later: a daemon that bound the temp directory is then not where a script run now
        // computes. So when the XDG answer has no socket, the temp-directory answer is tried, and
        // kept when a socket is there (SocketPathBuilder.ClientCandidates, the same fallback for the
        // --attach relay). Without it the relay found nothing, the connect "restarted" the daemon
        // and a second one came up beside the first.
        var pick =
            $"_BD=\"${{_X:+$_X/beagle-term{suffix}}}\"; " +
            $"_BD=\"${{_BD:-$_T/beagle-term-$(id -un){suffix}}}\"; " +
            $"SOCK=\"$_BD/{SocketName}.sock\"; " +
            $"{fits} || SOCK=\"$_BD/{shortName}.sock\"" +
            (suffix.Length == 0 ? "" :
                $"; {fits} || {{ " +
                $"_BD=\"${{_X:+$_X/beagle-term{compact}}}\"; " +
                $"_BD=\"${{_BD:-$_T/beagle-term-$(id -un){compact}}}\"; " +
                $"SOCK=\"$_BD/{shortName}.sock\"; }}") +
            $"; {fits} || {{ " +
            "_P=\"${_X:-$_T}\"; " +
            $"_BD=\"$_P/bt-$(printf '%s' \"$(id -un){suffix}\" | sha256sum | cut -c1-8)\"; " +
            $"SOCK=\"$_BD/{shortName}.sock\"; }}";

        var defaults =
            "_T=\"${TMPDIR:-/tmp}\"; _T=\"${_T%/}\"; " +
            "_X=\"${XDG_RUNTIME_DIR:-}\"; [ -n \"$_X\" ] && [ -d \"$_X\" ] || _X=; " +
            pick + "; " +
            "if [ -n \"$_X\" ] && [ ! -S \"$SOCK\" ]; then " +
            "_S1=\"$SOCK\"; _B1=\"$_BD\"; _X1=\"$_X\"; _X=; " + pick + "; " +
            "[ -S \"$SOCK\" ] || { SOCK=\"$_S1\"; _BD=\"$_B1\"; }; _X=\"$_X1\"; fi";

        return
            $"_RT=\"${{{runtimeVar}:-}}\"; " +
            $"_PF=\"${{{PathSettings.FileVariable}:-$HOME/.config/beagleterm/{PathSettings.FileName}}}\"; " +
            "[ -n \"$_RT\" ] || [ ! -r \"$_PF\" ] || " +
            "_RT=$(sed -n 's/^[[:space:]]*runtime[[:space:]]*=[[:space:]]*//p' \"$_PF\" | tail -n 1 | " +
            "sed 's/[[:space:]]*$//; s/^\"\\(.*\\)\"$/\\1/'); " +
            "case \"$_RT\" in \"~\") _RT=\"$HOME\" ;; \"~/\"*) _RT=\"$HOME/${_RT#\\~/}\" ;; /*) ;; *) _RT= ;; esac; " +
            $"if [ -n \"$_RT\" ]; then {configured}; else {defaults}; fi";
    }
}
