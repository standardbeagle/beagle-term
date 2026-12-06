using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// <c>process.resolvePath</c>: which file a path printed in a terminal names.
///
/// <para>
/// A relative path is relative to the program that printed it, and that is rarely the terminal's
/// start directory: Claude Code started from <c>~/work/personal/story</c> and working in
/// <c>~/work/core/track</c> prints <c>docs/design/x.md</c> meaning the latter, and says so to no
/// one (no OSC 7). Only the host knows where each process in the terminal stands, so the daemon
/// decides: it tries the working directory of every process under the terminal, the deepest first
/// (an agent or an editor under the shell), then what the window last knew (<c>fallbackCwd</c>), and
/// answers the first candidate that exists. When none does it answers the deepest process's guess
/// with <c>exists: false</c>, so the viewer says "not found" for a real path rather than nothing.
/// </para>
///
/// <para>
/// Not containment: like <c>file.*</c> this answers for anything the daemon's uid can stat (see
/// AGENTS.md, security §1). It only stats; it never reads a file.
/// </para>
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    private const int MaxResolvePathChars = 4096;

    private void RegisterResolvePathMethods() => Register("process.resolvePath", RpcWork.Plumbing, HandleResolvePath);

    private async Task HandleResolvePath(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;
        var path = request.GetStringParam("path");
        var fallback = request.GetStringParam("fallbackCwd");
        if (string.IsNullOrWhiteSpace(path) || path.Length > MaxResolvePathChars || path.Contains('\0')
            || (fallback is not null && (fallback.Length > MaxResolvePathChars || fallback.Contains('\0'))))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "A path is required", cancellationToken);
            return;
        }

        var bases = new List<string>();
        if (request.GetStringParam("processId") is { Length: > 0 } processId
            && TryGetLiveProcess(processId, out var managed) && managed.Model.Pid is { } pid and > 0)
            bases.AddRange(ProcessDirectories.WorkingDirectories(pid));
        if (fallback is { Length: > 0 }) bases.Add(fallback);

        var (resolved, exists) = PrintedPathResolver.Resolve(path, bases, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            p => File.Exists(p) || Directory.Exists(p));
        await client.WriteResponseAsync(request.Id, new { path = resolved, exists }, cancellationToken);
    }
}

/// <summary>Which file a printed path names, given where to look. Pure apart from <c>exists</c>.</summary>
internal static class PrintedPathResolver
{
    public static (string Path, bool Exists) Resolve(string path, IEnumerable<string> bases, string home, Func<string, bool> exists)
    {
        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
            path = string.IsNullOrEmpty(home) ? path : Path.Combine(home, path.Length > 2 ? path[2..] : "");
        if (Path.IsPathRooted(path))
        {
            var full = Normalize(path);
            return (full, exists(full));
        }

        string? first = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dir in bases)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Path.IsPathRooted(dir) || !seen.Add(dir)) continue;
            var candidate = Normalize(Path.Combine(dir, path));
            first ??= candidate;
            if (exists(candidate)) return (candidate, true);
        }
        return (first ?? path, false);
    }

    private static string Normalize(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception) { return path; }
    }
}

/// <summary>Where the processes of a terminal stand. Linux reads <c>/proc</c>; elsewhere it knows nothing.</summary>
internal static class ProcessDirectories
{
    /// <summary>A terminal holds a handful of processes; a fork bomb must not make a click slow.</summary>
    private const int MaxProcesses = 512;

    /// <summary>The working directories of <paramref name="rootPid"/> and its descendants, the deepest first, each once.</summary>
    public static IReadOnlyList<string> WorkingDirectories(int rootPid)
    {
        if (!OperatingSystem.IsLinux()) return [];
        var tree = DescendantsByDepth(rootPid, ParentMap());
        var dirs = new List<string>();
        for (var i = tree.Count - 1; i >= 0; i--)
            if (CwdOf(tree[i]) is { } cwd && !dirs.Contains(cwd)) dirs.Add(cwd);
        return dirs;
    }

    /// <summary>The root and its descendants in breadth-first order (so deeper ones come later), bounded.</summary>
    internal static List<int> DescendantsByDepth(int rootPid, IReadOnlyDictionary<int, int> parentOf)
    {
        var children = new Dictionary<int, List<int>>();
        foreach (var (pid, ppid) in parentOf)
        {
            if (!children.TryGetValue(ppid, out var list)) children[ppid] = list = [];
            list.Add(pid);
        }
        var order = new List<int> { rootPid };
        for (var i = 0; i < order.Count && order.Count < MaxProcesses; i++)
            if (children.TryGetValue(order[i], out var kids))
                foreach (var kid in kids.Order())
                    if (order.Count < MaxProcesses && !order.Contains(kid)) order.Add(kid);
        return order;
    }

    private static Dictionary<int, int> ParentMap()
    {
        var map = new Dictionary<int, int>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(dir), out var pid)) continue;
                try
                {
                    var stat = File.ReadAllText(Path.Combine(dir, "stat"));
                    // "pid (comm) state ppid ..." — comm may hold spaces and parens; ppid follows the last ')'.
                    var close = stat.LastIndexOf(')');
                    if (close < 0) continue;
                    var fields = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (fields.Length > 1 && int.TryParse(fields[1], out var ppid)) map[pid] = ppid;
                }
                catch (Exception) { /* exited while we looked */ }
            }
        }
        catch (Exception) { /* no /proc */ }
        return map;
    }

    private static string? CwdOf(int pid)
    {
        try { return new DirectoryInfo($"/proc/{pid}/cwd").ResolveLinkTarget(returnFinalTarget: false)?.FullName; }
        catch (Exception) { return null; }
    }
}
