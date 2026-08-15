using System.Diagnostics;

namespace BeagleTerm.Utilities;

/// <summary>
/// Discovery handshake for the persistent local SessionServer (<c>--local</c> mode).
///
/// The server records its Unix domain socket path + PID to a well-known per-user file so the GUI
/// can RECONNECT to a surviving local daemon after a restart — the tmux contract — instead
/// of spawning a fresh server (and losing all session state) on every launch. This mirrors
/// the well-known-socket + PID-file discovery the WSL/SSH daemons already use. The recorded PID
/// lets a fresh GUI tell a live daemon from a stale entry; a connect + health probe is the
/// authoritative liveness check on top of that.
/// </summary>
public static class LocalServerDiscovery
{
    /// <summary>
    /// Well-known file holding "{socketPath}\n{pid}". Lives in the same per-user runtime dir as the
    /// session-server sockets (<c>$XDG_RUNTIME_DIR/beagle-term</c> or <c>{TEMP}/beagle-term-{user}</c>).
    /// </summary>
    public static string FilePath =>
        Path.ChangeExtension(SocketPathBuilder.Build("local-server"), ".info");

    /// <summary>A discovered, still-running local server endpoint.</summary>
    public sealed record Endpoint(string SocketPath, int Pid);

    /// <summary>Records the running server's socket path + this process's PID. Best-effort.</summary>
    public static void Write(string socketPath)
    {
        var path = FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        // Write atomically via temp + rename so a concurrent reader (a second GUI probing for a
        // live daemon) never observes a half-written entry (e.g. a socket path with no PID line).
        var tmp = $"{path}.{Environment.ProcessId}.tmp";
        File.WriteAllText(tmp, $"{socketPath}\n{Environment.ProcessId}");
        try
        {
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch { /* best effort */ }
            throw;
        }
    }

    /// <summary>Removes the discovery file (called on the server's clean shutdown). Best-effort.</summary>
    public static void Clear()
    {
        try { File.Delete(FilePath); } catch { /* best effort */ }
    }

    /// <summary>
    /// Stops the recorded local daemon — the local analogue of <c>tmux kill-server</c>. Kills the
    /// recorded live PID and clears the discovery entry. Returns true if a daemon was stopped.
    /// Needed for a full local reset and (on Windows) to release the loaded-DLL locks before
    /// rebuilding the SessionServer.
    /// </summary>
    /// <remarks>
    /// Covers only the CURRENT runtime namespace. Prefer <see cref="StopAll"/>: a daemon started
    /// under a different namespace — which is exactly how an isolated E2E backend separates
    /// itself, by setting <c>UID</c> (see <see cref="SocketPathBuilder"/>) — is invisible here.
    /// Reporting "no running daemon" while one is very much running is worse than saying nothing:
    /// it reads as "nothing to clean up" at the moment a stale daemon is about to serve the next
    /// request with old code.
    /// </remarks>
    public static bool StopRunning()
    {
        var endpoint = ReadLive();
        Clear();
        if (endpoint is null) return false;

        return Kill(endpoint.Pid);
    }

    /// <summary>A live local daemon found in some runtime namespace.</summary>
    /// <param name="Namespace">Runtime directory it was discovered in.</param>
    public sealed record Discovered(string Namespace, Endpoint Endpoint);

    /// <summary>
    /// Finds every live local daemon reachable from this machine's runtime directories.
    /// <para>
    /// The namespace is <c>{TEMP}/beagle-term-{UID|UserName}</c> (or <c>$XDG_RUNTIME_DIR</c>), so a
    /// process started with a different <c>UID</c> value lands in a sibling directory that a
    /// namespace-local lookup cannot see.
    /// </para>
    /// </summary>
    public static IReadOnlyList<Discovered> FindAll()
    {
        var found = new List<Discovered>();

        foreach (var dir in CandidateRuntimeDirs())
        {
            try
            {
                var info = Path.Combine(dir, "local-server.info");
                if (!File.Exists(info)) continue;
                if (ReadLiveFrom(info) is { } endpoint)
                    found.Add(new Discovered(dir, endpoint));
            }
            catch
            {
                // Unreadable directory — most plausibly another user's on a shared /tmp.
                // Skipping is correct: it is not ours to inspect, let alone stop.
            }
        }

        return found;
    }

    /// <summary>
    /// Stops every live local daemon this user owns, in any runtime namespace.
    /// Returns the namespaces actually stopped.
    /// </summary>
    /// <remarks>
    /// Ownership is enforced by the OS rather than re-implemented here: killing a process owned
    /// by another user throws, and that namespace is skipped. On a shared <c>/tmp</c> the sibling
    /// directories may genuinely belong to other people.
    /// </remarks>
    public static IReadOnlyList<string> StopAll()
    {
        var stopped = new List<string>();

        foreach (var (ns, endpoint) in FindAll())
        {
            if (!Kill(endpoint.Pid)) continue;

            stopped.Add(ns);
            try { File.Delete(Path.Combine(ns, "local-server.info")); }
            catch { /* best effort — the daemon is dead either way */ }
        }

        return stopped;
    }

    /// <summary>
    /// Runtime directories that may hold a daemon: the current one, <c>$XDG_RUNTIME_DIR</c>, and
    /// every <c>beagle-term-*</c> sibling under the temp root.
    /// </summary>
    private static IEnumerable<string> CandidateRuntimeDirs()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var current = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(current) && seen.Add(current))
            yield return current;

        var xdg = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrEmpty(xdg))
        {
            var xdgDir = Path.Combine(xdg, "beagle-term");
            if (Directory.Exists(xdgDir) && seen.Add(xdgDir))
                yield return xdgDir;
        }

        string[] siblings;
        try { siblings = Directory.GetDirectories(Path.GetTempPath(), "beagle-term-*"); }
        catch { yield break; }

        foreach (var dir in siblings)
            if (seen.Add(dir))
                yield return dir;
    }

    /// <summary>Kills a daemon PID and its tree. False when already gone, or not ours to kill.</summary>
    private static bool Kill(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit(5000);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Reads the discovery file and returns the endpoint IF the recorded process is still alive.
    /// Returns null when the file is missing/malformed or the daemon is dead (stale entry).
    /// A subsequent connect + health probe is still required to rule out PID reuse.
    /// </summary>
    public static Endpoint? ReadLive() => ReadLiveFrom(FilePath);

    /// <summary>Same as <see cref="ReadLive"/> for a discovery file in any runtime namespace.</summary>
    private static Endpoint? ReadLiveFrom(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return null;

            var parts = File.ReadAllText(filePath).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return null;
            var socketPath = parts[0].Trim();
            if (socketPath.Length == 0) return null;
            if (!int.TryParse(parts[1].Trim(), out var pid)) return null;
            if (!IsProcessAlive(pid)) return null;

            return new Endpoint(socketPath, pid);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch
        {
            return false; // no such process
        }
    }
}
