using System.Runtime.InteropServices;
using System.Text;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Gives the long-lived processes of this binary a name of their own on Linux, so a low-memory
/// killer (earlyoom, systemd-oomd, nohang) and a person reading <c>top</c> can tell them apart from
/// a build.
///
/// <para>
/// Those tools match the kernel's 15-character <c>comm</c>, which is the executable's file name:
/// <c>dotnet</c> for the framework-dependent payload, <c>workspace-serve</c> for the self-contained
/// one. <c>dotnet</c> is exactly the name a build host's earlyoom policy PREFERS to kill (it is
/// what <c>dotnet build</c> / <c>dotnet test</c> are called), so the session server was picked
/// alongside them, and every terminal it held went with it. An <c>--avoid</c> rule on <c>dotnet</c>
/// would protect the builds the policy exists to stop; a distinct name lets it single out this
/// process.
/// </para>
///
/// <para>
/// Only <c>comm</c> changes. <c>/proc/&lt;pid&gt;/cmdline</c> and <c>/proc/&lt;pid&gt;/exe</c> are untouched, so
/// <c>pkill -f</c> / <c>pgrep -f</c> patterns (every daemon matcher in this repository, e.g.
/// <c>RemoteHostLayout.KillOrphanDaemonsScript</c>) and <see cref="Environment.ProcessPath"/> see the
/// same thing as before. Matching by <c>comm</c> (<c>pkill dotnet</c>, <c>pgrep -x dotnet</c>) would no
/// longer find the daemon; nothing here does that.
/// </para>
///
/// <para>
/// The process's name is its MAIN thread's name. <c>prctl(PR_SET_NAME)</c> names the calling thread,
/// so it is used only when the caller is the main thread (it is: every mode calls this at its start,
/// before its first <c>await</c>). On any other thread the name is written through
/// <c>/proc/self/comm</c>, which the kernel applies to the thread-group leader. The result is read
/// back from <c>/proc/self/comm</c> rather than assumed. The runtime names its own threads
/// (<c>.NET TP Worker</c>, <c>.NET Finalizer</c>, …) but never the main thread, so the name holds
/// for the life of the process — <c>ProcessTitleTests</c> checks it from outside.
/// </para>
/// </summary>
internal static class ProcessTitle
{
    /// <summary>The session server: <c>--daemon</c> (WSL/SSH host) and <c>--local</c> (this machine).</summary>
    internal const string Daemon = "beagle-sessiond";

    /// <summary>The <c>--attach</c> relay, one per WSL/SSH bridge.</summary>
    internal const string Attach = "beagle-attach";

    /// <summary>The kernel's limit: TASK_COMM_LEN is 16 with the terminating NUL; longer names are cut.</summary>
    internal const int MaxLength = 15;

    private const int PR_SET_NAME = 15;

    [DllImport("libc", EntryPoint = "prctl", SetLastError = true)]
    private static extern int Prctl(int option, byte[] arg2, nint arg3, nint arg4, nint arg5);

    /// <summary>
    /// Names this process <paramref name="name"/> on Linux. Returns the name the kernel now reports
    /// for it, or null off Linux or when it could not be set. Never throws: a daemon with the old
    /// name still serves.
    /// </summary>
    internal static string? Set(string name)
    {
        if (!OperatingSystem.IsLinux()) return null;
        if (name.Length is 0 or > MaxLength) throw new ArgumentException($"a process name is 1-{MaxLength} characters", nameof(name));

        try
        {
            if (OnMainThread())
            {
                var bytes = Encoding.ASCII.GetBytes(name + "\0");
                if (Prctl(PR_SET_NAME, bytes, 0, 0, 0) != 0)
                    throw new IOException($"prctl(PR_SET_NAME) failed: errno {Marshal.GetLastPInvokeError()}");
            }
            else
            {
                File.WriteAllText("/proc/self/comm", name);
            }
            return Current();
        }
        catch (Exception ex)
        {
            ServerLog.Log($"process name: could not set '{name}': {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>This process's name as the kernel reports it (<c>/proc/self/comm</c>), or null.</summary>
    internal static string? Current()
    {
        try { return File.ReadAllText("/proc/self/comm").TrimEnd('\n'); }
        catch { return null; }
    }

    /// <summary>
    /// Whether the calling thread is the thread-group leader: <c>/proc/thread-self</c> links to
    /// <c>&lt;pid&gt;/task/&lt;tid&gt;</c>, and the main thread's tid is the pid.
    /// </summary>
    private static bool OnMainThread()
    {
        var target = new FileInfo("/proc/thread-self").LinkTarget;
        if (target is null) return false;
        var parts = target.Split('/');
        return parts.Length == 3 && parts[0] == parts[2];
    }

    /// <summary>
    /// A line for the daemon log about how a low-memory killer sees this process: its name, and its
    /// <c>oom_score_adj</c> (inherited — an unprivileged process can raise it but never lower it below
    /// what it was started with) and <c>oom_score</c>. Null off Linux.
    /// </summary>
    internal static string? OomStanding()
    {
        if (!OperatingSystem.IsLinux()) return null;
        return $"process name={Current() ?? "?"} oom_score_adj={ReadProc("oom_score_adj")} oom_score={ReadProc("oom_score")}";
    }

    /// <summary>
    /// What a SIGTERM met: this process's resident memory and the host's available memory and swap.
    /// A SIGTERM that was not a <c>server.shutdown</c> carries no sender, and the commonest sender on
    /// a busy host is a low-memory killer, which leaves memory near empty when it acts; this is the
    /// line that says so in the daemon's own log. Null off Linux.
    /// </summary>
    internal static string? MemoryAtSignal()
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            var mem = ReadMeminfo();
            var rss = File.ReadLines("/proc/self/status").FirstOrDefault(l => l.StartsWith("VmRSS:", StringComparison.Ordinal))
                ?.Substring(6).Trim() ?? "?";
            var total = mem.GetValueOrDefault("MemTotal");
            var avail = mem.GetValueOrDefault("MemAvailable");
            var swapTotal = mem.GetValueOrDefault("SwapTotal");
            var swapFree = mem.GetValueOrDefault("SwapFree");
            var low = total > 0 && avail * 100 / total <= 10 && (swapTotal == 0 || swapFree * 100 / swapTotal <= 10);
            return $"VmRSS={rss} host MemAvailable={avail / 1024} of {total / 1024} MiB, SwapFree={swapFree / 1024} of {swapTotal / 1024} MiB" +
                (low ? " — memory is nearly exhausted, so this is most likely a low-memory killer (earlyoom, systemd-oomd); see its log" : "");
        }
        catch (Exception ex)
        {
            return $"(memory unreadable: {ex.GetType().Name})";
        }
    }

    private static string ReadProc(string file)
    {
        try { return File.ReadAllText($"/proc/self/{file}").Trim(); }
        catch { return "?"; }
    }

    private static Dictionary<string, long> ReadMeminfo()
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines("/proc/meminfo"))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var value = line[(colon + 1)..].Trim();
            var space = value.IndexOf(' ');
            if (long.TryParse(space > 0 ? value[..space] : value, out var kb)) result[line[..colon]] = kb;
        }
        return result;
    }
}
