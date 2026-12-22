using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities.ClaudeAccounts;

/// <summary>A live terminal of this daemon, as the capability needs it.</summary>
internal sealed record ClaudeTerminal(string ProcessId, string? Name, int Pid, Func<bool> StoppedOnLimit);

/// <summary>A Claude session and the config folder it runs on.</summary>
internal sealed record ClaudeRunning(string Dir, ClaudeAccountSession Session);

/// <summary>The config folders of this host and the Claude sessions on them. Folders are listed by name; no file in one is opened.</summary>
internal static class ClaudeHost
{
    internal const string AccountsDirName = ".claude-accounts";
    internal const int MaxFolders = 32;
    /// <summary>Whether two paths are one, as this system's own file system has it.</summary>
    internal static readonly StringComparer Paths = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary><c>~/.claude</c>, then each <c>~/.claude-accounts/&lt;name&gt;</c>, then any other folder a session runs on.</summary>
    internal static List<ClaudeFolder> Folders(string home, IEnumerable<string> inUse)
    {
        var folders = new List<ClaudeFolder> { new(RealPath(Path.Combine(home, ".claude")), "~/.claude", true) };
        try
        {
            var root = new DirectoryInfo(Path.Combine(home, AccountsDirName));
            if (root.Exists)
                folders.AddRange(root.EnumerateDirectories()
                    .Where(d => !d.Name.StartsWith('.') && (d.Attributes & FileAttributes.ReparsePoint) == 0)
                    .OrderBy(d => d.Name, StringComparer.Ordinal)
                    .Select(d => new ClaudeFolder(RealPath(d.FullName), d.Name, false)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        foreach (var dir in inUse.Distinct(Paths))
            if (folders.All(f => !Paths.Equals(f.Dir, dir))) folders.Add(new(dir, Path.GetFileName(dir), false));
        return folders.Count > MaxFolders ? folders[..MaxFolders] : folders;
    }

    /// <summary>
    /// The folder a path leads to, with every link on the way followed: a folder holds one sign-in whatever it is called, so
    /// two names for it must not count as two.
    /// </summary>
    internal static string RealPath(string path)
    {
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            for (var hops = 0; hops < 40; hops++)
            {
                var at = Path.GetPathRoot(full) ?? "";
                string? moved = null;
                foreach (var part in full[at.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
                {
                    at = Path.Combine(at, part);
                    if (new DirectoryInfo(at).ResolveLinkTarget(returnFinalTarget: false) is not { } target) continue;
                    moved = Path.GetFullPath(target.FullName + full[at.Length..]);
                    break;
                }
                if (moved is null) return full;
                full = Path.TrimEndingDirectorySeparator(moved);
            }
            return full;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return path; }
    }

    /// <summary>
    /// The outermost Claude processes (one started by another Claude is that session's own work) and the folder each runs on;
    /// one under a terminal of this daemon is named by it.
    /// </summary>
    internal static List<ClaudeRunning> Sessions(IReadOnlyList<AgentProcessDetector.ProcInfo> processes,
        IReadOnlyCollection<ClaudeTerminal> terminals, Func<int, string> configDirOf)
    {
        var byPid = new Dictionary<int, AgentProcessDetector.ProcInfo>();
        foreach (var p in processes) byPid[p.Pid] = p;
        var byRoot = terminals.Where(t => t.Pid > 0).GroupBy(t => t.Pid).ToDictionary(g => g.Key, g => g.First());
        var found = new List<ClaudeRunning>();
        foreach (var p in processes)
        {
            if (AgentProcessDetector.Match(p) != "claude") continue;
            ClaudeTerminal? terminal = null;
            var nested = false;
            var at = p;
            for (var depth = 0; depth < 64; depth++)
            {
                if (byRoot.TryGetValue(at.Pid, out var t)) { terminal = t; break; }
                if (!byPid.TryGetValue(at.ParentPid, out var parent) || parent.Pid == at.Pid) break;
                if (AgentProcessDetector.Match(parent) == "claude") { nested = true; break; }
                at = parent;
            }
            if (nested) continue;
            found.Add(new(Path.TrimEndingDirectorySeparator(configDirOf(p.Pid)), terminal is null
                ? new ClaudeAccountSession(null, null, false)
                : new ClaudeAccountSession(terminal.ProcessId, terminal.Name, terminal.StoppedOnLimit())));
        }
        return found;
    }
}
