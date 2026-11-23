using System.Collections.Concurrent;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Tmux pane numbers for the daemon's terminals — what the fake <c>tmux</c> (beaglectl under that
/// name, see <see cref="FakeTmuxEnvironment"/>) answers <c>%N</c> and <c>@N</c> with.
///
/// <para>
/// Every <c>process.spawn</c> gets a pane number, daemon-wide and never reused, and is its own
/// window (<c>@N</c> with the same N). A pane opened by <c>split-window</c> joins the window of the
/// pane it split, so <c>list-panes -t @N</c> answers the leader and the teammates it opened, leader
/// first — Claude Code's agent teams drop the first row as "the leader".
/// </para>
/// <para>
/// A pane outlives its process across <c>respawn-pane</c>: the number is re-pointed at the new
/// process, and the old process's exit must not take the binding with it, so removal is by value.
/// </para>
/// </summary>
internal sealed class PaneRegistry
{
    internal sealed record Pane(int Number, int Window, string? Title, string? Cwd = null);

    private int _next;
    private readonly ConcurrentDictionary<string, Pane> _byProcess = new();
    private readonly ConcurrentDictionary<int, string> _byNumber = new();

    /// <summary>A fresh pane number. Bind it once the process exists.</summary>
    public int Allocate() => Interlocked.Increment(ref _next);

    public static string PaneId(int number) => "%" + number;
    public static string WindowId(int window) => "@" + window;

    public void Bind(string processId, int number, int window, string? title = null, string? cwd = null)
    {
        _byProcess[processId] = new Pane(number, window, title, cwd);
        _byNumber[number] = processId;
    }

    /// <summary>Points an existing pane at a new process (respawn-pane). The old process keeps no pane.</summary>
    public void Rebind(string oldProcessId, string newProcessId)
    {
        if (!_byProcess.TryRemove(oldProcessId, out var pane)) return;
        _byProcess[newProcessId] = pane;
        _byNumber[pane.Number] = newProcessId;
    }

    public bool TryGet(string processId, out Pane pane) => _byProcess.TryGetValue(processId, out pane!);

    public void SetTitle(string processId, string title)
    {
        if (_byProcess.TryGetValue(processId, out var pane))
            _byProcess[processId] = pane with { Title = title };
    }

    public void SetCwd(string processId, string cwd)
    {
        if (_byProcess.TryGetValue(processId, out var pane))
            _byProcess[processId] = pane with { Cwd = cwd };
    }

    /// <summary>
    /// The process a target names: <c>%N</c>; <c>@N</c>, a window, names its first pane (tmux's
    /// "the window's active pane", and the leader while it lives); or a process id as-is.
    /// </summary>
    public string? ResolveProcess(string? target)
    {
        if (string.IsNullOrEmpty(target)) return null;
        if (target[0] == '%' && int.TryParse(target.AsSpan(1), out var n))
            return _byNumber.TryGetValue(n, out var pid) ? pid : null;
        if (target[0] == '@')
            return int.TryParse(target.AsSpan(1), out var w) && InWindow(w) is [var first, ..] ? first.ProcessId : null;
        return _byProcess.ContainsKey(target) ? target : null;
    }

    /// <summary>
    /// The window a target names: <c>@N</c> while any pane is in it (the leader may have exited and
    /// left its teammates), or the window of the pane (or process) it names.
    /// </summary>
    public int? ResolveWindow(string? target)
    {
        if (string.IsNullOrEmpty(target)) return null;
        if (target[0] == '@')
            return int.TryParse(target.AsSpan(1), out var w) && _byProcess.Values.Any(p => p.Window == w) ? w : null;
        return ResolveProcess(target) is { } pid && _byProcess.TryGetValue(pid, out var pane) ? pane.Window : null;
    }

    /// <summary>The panes of a window, the pane that opened it first, then by number.</summary>
    public IReadOnlyList<(string ProcessId, Pane Pane)> InWindow(int window) =>
        _byProcess.Where(kv => kv.Value.Window == window)
            .Select(kv => (kv.Key, kv.Value))
            .OrderBy(p => p.Value.Number == window ? 0 : 1)
            .ThenBy(p => p.Value.Number)
            .ToList();

    /// <summary>The process at the root of a window — the leader.</summary>
    public string? RootOf(int window) => _byNumber.TryGetValue(window, out var pid)
        && _byProcess.TryGetValue(pid, out var pane) && pane.Window == window ? pid : null;

    /// <summary>Forgets a process that exited. A pane already re-pointed at another process is left alone.</summary>
    public void Forget(string processId)
    {
        if (_byProcess.TryRemove(processId, out var pane))
            _byNumber.TryRemove(new KeyValuePair<int, string>(pane.Number, processId));
    }
}
