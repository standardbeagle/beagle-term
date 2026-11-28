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
    /// 16s). The diagnostics IPC socket stays on, for <c>dotnet-dump</c>/<c>dotnet-stack</c>; its
    /// leftovers are swept by the daemon. The daemon removes the variable from its own environment
    /// at startup, so the user's shells and their programs never inherit it.
    /// </para>
    /// </summary>
    public string WithInstance(string command) =>
        $"env {BeagleTermPaths.InstanceVariable}={Instance} {MallocArenaMax} {DaemonLaunchEnvironment.DisableDebugger} {command}";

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

    private static string BuildSocketPathPrologue(string instance)
    {
        var suffix = SocketPathBuilder.InstanceSuffixFor(instance);
        var shortName = SocketPathBuilder.ShortSocketName(SocketName);
        var max = SocketPathBuilder.MaxSocketPathBytes;

        var prologue =
            $"_BD=\"${{XDG_RUNTIME_DIR:+${{XDG_RUNTIME_DIR}}/beagle-term{suffix}}}\"; " +
            $"_BD=\"${{_BD:-/tmp/beagle-term-$(id -un){suffix}}}\"; " +
            $"SOCK=\"$_BD/{SocketName}.sock\"; " +
            $"[ ${{#SOCK}} -le {max} ] || SOCK=\"$_BD/{shortName}.sock\"";

        if (suffix.Length == 0) return prologue;

        var compact = SocketPathBuilder.CompactInstanceSuffixFor(instance);
        return prologue + "; " +
            $"[ ${{#SOCK}} -le {max} ] || {{ " +
            $"_BD=\"${{XDG_RUNTIME_DIR:+${{XDG_RUNTIME_DIR}}/beagle-term{compact}}}\"; " +
            $"_BD=\"${{_BD:-/tmp/beagle-term-$(id -un){compact}}}\"; " +
            $"SOCK=\"$_BD/{shortName}.sock\"; }}";
    }
}
