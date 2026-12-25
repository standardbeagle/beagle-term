using System.Collections.Concurrent;
using System.Text.Json;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>
/// The daemon's own record of which worktree a task owns, written when the worktree is created for
/// that task. A request that names a task id is held to that worktree: the wide cwd authority
/// stays for ordinary requests, but a task's panels and agent tooling cannot be pointed at the main
/// checkout or at another task by a wrong path, because the daemon decides from this record and not
/// from what the caller says.
///
/// <para>
/// Persisted beside the daemon's other data so it survives a restart (the task itself does, as a
/// desktop attachment). A file that cannot be read leaves the registry empty, which refuses
/// task-scoped requests rather than widening them.
/// </para>
/// </summary>
internal sealed class TaskWorktreeRegistry
{
    public const int MaxTasks = 1024;

    private readonly ConcurrentDictionary<string, string> _roots = new(StringComparer.Ordinal);
    private readonly string? _path;
    private readonly object _writeLock = new();

    public TaskWorktreeRegistry(string? path = null)
    {
        _path = path;
        if (path is null || !File.Exists(path)) return;
        try
        {
            var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
            if (loaded is null) return;
            foreach (var (id, root) in loaded.Take(MaxTasks)) _roots[id] = root;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
    }

    public static bool IsValidTaskId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or ':');

    public bool Bind(string taskId, string worktreeRoot)
    {
        if (!IsValidTaskId(taskId) || string.IsNullOrWhiteSpace(worktreeRoot)) return false;
        if (!_roots.ContainsKey(taskId) && _roots.Count >= MaxTasks) return false;
        _roots[taskId] = worktreeRoot;
        Persist();
        return true;
    }

    public bool Unbind(string taskId)
    {
        var removed = _roots.TryRemove(taskId, out _);
        if (removed) Persist();
        return removed;
    }

    /// <summary>Drops every task bound to this worktree, once it has been removed.</summary>
    public void UnbindRoot(string worktreeRoot)
    {
        var removed = false;
        foreach (var (id, root) in _roots.ToArray())
            if (SameRoot(root, worktreeRoot)) removed |= _roots.TryRemove(id, out _);
        if (removed) Persist(); // once: each write can wait for a held file
    }

    public bool TryGetRoot(string taskId, out string root) => _roots.TryGetValue(taskId, out root!);

    /// <summary>Same worktree? Case-insensitive off Linux, where paths are not case-sensitive.</summary>
    public static bool SameRoot(string a, string b) =>
        string.Equals(Trim(a), Trim(b), OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string Trim(string p) => p.Replace('\\', '/').TrimEnd('/');

    private void Persist()
    {
        if (_path is null) return;
        lock (_writeLock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_roots.ToDictionary(kv => kv.Key, kv => kv.Value)));
                SharedFile.Replace(tmp, _path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
