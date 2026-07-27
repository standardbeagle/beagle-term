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
    public static bool StopRunning()
    {
        var endpoint = ReadLive();
        Clear();
        if (endpoint is null) return false;

        try
        {
            using var p = Process.GetProcessById(endpoint.Pid);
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
    public static Endpoint? ReadLive()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;

            var parts = File.ReadAllText(FilePath).Split('\n', StringSplitOptions.RemoveEmptyEntries);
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
