using System.Collections.Concurrent;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Tmux pane numbers for the daemon's terminals — what the fake <c>tmux</c> (bctl under that
/// name, see <see cref="FakeTmuxEnvironment"/>) answers <c>%N</c> and <c>@N</c> with.
///
/// <para>
/// Every <c>process.spawn</c> gets a pane number, daemon-wide and never reused, and is its own
/// window (<c>@N</c> with the same N). A pane opened by <c>split-window</c> joins the window of the
/// pane it split, so <c>list-panes -t @N</c> answers the leader and the teammates it opened, leader
/// first — Claude Code's agent teams drop the first row as "the leader".
/// </para>
/// <para>
/// A window can be named (<c>new-window -n</c>, <c>rename-window</c>) and is then a target by name.
/// A window made by <c>new-window</c> / <c>break-pane</c> remembers the window it was opened from
/// (<see cref="OpenerOf"/>), so a notice about it reaches the GUI that asked before any GUI holds a
/// pane of it — <c>new-window</c> followed at once by <c>split-window -t</c> it.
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
    private readonly ConcurrentDictionary<int, string> _windowNames = new();
    private readonly ConcurrentDictionary<int, string> _windowDesktops = new();
    private readonly ConcurrentDictionary<int, int> _openers = new();
    private readonly ConcurrentDictionary<int, string> _activePane = new();
    private readonly ConcurrentDictionary<int, int> _current = new();
    // Orders a window becoming empty (and its metadata being dropped) against a pane joining it.
    private readonly object _windowLock = new();

    internal const int MaxWindowNameChars = 64;

    /// <summary>A fresh pane number. Bind it once the process exists.</summary>
    public int Allocate() => Interlocked.Increment(ref _next);

    public static string PaneId(int number) => "%" + number;
    public static string WindowId(int window) => "@" + window;

    /// <summary>A pane appeared (<c>opened: true</c>) or went: (processId, pane, opened). Set by the process handler.</summary>
    internal Action<string, Pane, bool>? Changed { get; set; }

    public void Bind(string processId, int number, int window, string? title = null, string? cwd = null)
    {
        bool fresh;
        Pane bound;
        lock (_windowLock)
        {
            fresh = !_byNumber.ContainsKey(number);
            bound = new Pane(number, window, title, cwd);
            _byProcess[processId] = bound;
            _byNumber[number] = processId;
        }
        if (fresh) Changed?.Invoke(processId, bound, true);
    }

    /// <summary>
    /// Points an existing pane at a new process (respawn-pane). The old process keeps no pane. False when it has none any more:
    /// it ended, or another respawn was first, and the new process has no pane either.
    /// </summary>
    public bool Rebind(string oldProcessId, string newProcessId)
    {
        lock (_windowLock)
        {
            if (!_byProcess.TryRemove(oldProcessId, out var pane)) return false;
            _byProcess[newProcessId] = pane;
            _byNumber[pane.Number] = newProcessId;
            _activePane.TryUpdate(pane.Window, newProcessId, oldProcessId); // the pane is as active as it was
            return true;
        }
    }

    public bool TryGet(string processId, out Pane pane) => _byProcess.TryGetValue(processId, out pane!);

    /// <summary>
    /// Binds a pane another daemon allocated (docs/design/live-upgrade.md): the same number and window,
    /// so <c>%N</c> in a program's <c>TMUX_PANE</c> keeps naming it, and the allocator moves past it.
    /// </summary>
    public void Restore(string processId, Pane pane)
    {
        int seen;
        while ((seen = Volatile.Read(ref _next)) < pane.Number && Interlocked.CompareExchange(ref _next, pane.Number, seen) != seen) { }
        Bind(processId, pane.Number, pane.Window, pane.Title, pane.Cwd);
    }

    public void SetTitle(string processId, string title)
    {
        lock (_windowLock)
            if (_byProcess.TryGetValue(processId, out var pane))
                _byProcess[processId] = pane with { Title = title };
    }

    public void SetCwd(string processId, string cwd)
    {
        lock (_windowLock)
            if (_byProcess.TryGetValue(processId, out var pane))
                _byProcess[processId] = pane with { Cwd = cwd };
    }

    /// <summary>Moves a pane to another window (break-pane, join-pane). False for a process with no pane.</summary>
    public bool Move(string processId, int window)
    {
        Pane pane;
        lock (_windowLock)
        {
            if (!_byProcess.TryGetValue(processId, out pane!)) return false;
            _byProcess[processId] = pane with { Window = window };
            foreach (var kv in _activePane)
                if (kv.Value == processId && kv.Key != window) _activePane.TryRemove(kv);
        }
        if (pane.Window != window) PruneIfEmpty(pane.Window);
        return true;
    }

    public void SetWindowName(int window, string? name)
    {
        if (name is { Length: > 0 }) _windowNames[window] = name;
        else _windowNames.TryRemove(window, out _);
    }

    public string? WindowName(int window) => _windowNames.TryGetValue(window, out var n) ? n : null;

    /// <summary>The desktop a window was given when it was made (new-window / break-pane).</summary>
    public void SetWindowDesktop(int window, string desktopId) => _windowDesktops[window] = desktopId;

    public string? WindowDesktop(int window) => _windowDesktops.TryGetValue(window, out var d) ? d : null;

    public void SetOpener(int window, int opener)
    {
        if (window != opener) _openers[window] = opener;
    }

    public int? OpenerOf(int window) => _openers.TryGetValue(window, out var o) ? o : null;

    /// <summary>The pane select-pane last chose in a window, or null (the leader then).</summary>
    public void SetActive(int window, string processId) => _activePane[window] = processId;

    public string? ActiveOf(int window) =>
        _activePane.TryGetValue(window, out var pid) && _byProcess.TryGetValue(pid, out var p) && p.Window == window ? pid : null;

    /// <summary>Every window that has a pane, in number order.</summary>
    public IReadOnlyList<int> Windows() => _byProcess.Values.Select(p => p.Window).Distinct().Order().ToList();

    /// <summary>The window with this name, when exactly one has it.</summary>
    public int? WindowNamed(string name)
    {
        var live = Windows().ToHashSet();
        var hits = _windowNames.Where(kv => kv.Value == name && live.Contains(kv.Key)).Select(kv => kv.Key).ToList();
        return hits.Count == 1 ? hits[0] : null;
    }

    /// <summary>The window a window was ultimately opened from — the "session" it belongs to.</summary>
    public int RootWindow(int window)
    {
        for (var hops = 0; hops < 16 && OpenerOf(window) is { } opener && opener != window; hops++) window = opener;
        return window;
    }

    /// <summary>
    /// Whether two panes are in one tmux session: their windows were opened, ultimately, from the same
    /// window. Every terminal the user opens is a session of its own; a pane split from it, a window
    /// it made with <c>new-window</c> and a pane broken out of either stay in its session.
    /// </summary>
    public bool SameSession(string processA, string processB) =>
        _byProcess.TryGetValue(processA, out var a) && _byProcess.TryGetValue(processB, out var b)
        && RootWindow(a.Window) == RootWindow(b.Window);

    /// <summary>The pane a session started from — the user's own tile its agent team runs in.</summary>
    public string? SessionLeaderOf(string processId) =>
        _byProcess.TryGetValue(processId, out var pane) ? RootOf(RootWindow(pane.Window)) : null;

    /// <summary>
    /// Makes a window its session's current one (new-window, a split, select-pane -t, without -d), so
    /// a later command with no target lands there — tmux's "new-window; split-window splits the new
    /// window".
    /// </summary>
    public void SetCurrent(int window) => _current[RootWindow(window)] = window;

    /// <summary>
    /// The pane a command with no target means, from the pane it runs in: the active pane of the
    /// session's current window, else the caller's own pane.
    /// </summary>
    public string? CurrentFrom(string callerProcessId)
    {
        if (!_byProcess.TryGetValue(callerProcessId, out var caller)) return null;
        return _current.TryGetValue(RootWindow(caller.Window), out var w) && FirstOf(w) is { } pid ? pid : callerProcessId;
    }

    /// <summary>
    /// The process a target names: <c>%N</c>; <c>~%N</c>, the current pane as seen from %N; <c>@N</c>, a window, names its first pane (tmux's
    /// "the window's active pane", and the leader while it lives); or a process id as-is.
    /// </summary>
    public string? ResolveProcess(string? target)
    {
        if (string.IsNullOrEmpty(target)) return null;
        if (target[0] == '~')
            return ResolveProcess(target[1..]) is { } from ? CurrentFrom(from) : null;
        if (target[0] == '%' && int.TryParse(target.AsSpan(1), out var n))
            return _byNumber.TryGetValue(n, out var pid) ? pid : null;
        if (target[0] == '@')
            return int.TryParse(target.AsSpan(1), out var w) ? FirstOf(w) : null;
        if (_byProcess.ContainsKey(target)) return target;
        return WindowNamed(target) is { } named ? FirstOf(named) : null;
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
        if (target[0] != '%' && target[0] != '~' && !_byProcess.ContainsKey(target) && WindowNamed(target) is { } named) return named;
        return ResolveProcess(target) is { } pid && _byProcess.TryGetValue(pid, out var pane) ? pane.Window : null;
    }

    /// <summary>A window's active pane: the one select-pane chose, else its first.</summary>
    private string? FirstOf(int window) =>
        ActiveOf(window) is { } a && _byProcess.TryGetValue(a, out var ap) && ap.Window == window ? a
            : InWindow(window) is [var first, ..] ? first.ProcessId : null;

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
        Pane? pane;
        bool closed;
        lock (_windowLock)
        {
            if (!_byProcess.TryRemove(processId, out pane)) return;
            closed = _byNumber.TryRemove(new KeyValuePair<int, string>(pane.Number, processId));
        }
        PruneIfEmpty(pane.Window);
        if (closed) Changed?.Invoke(processId, pane, false);
    }

    /// <summary>Window metadata entries held (names, desktops, openers, active panes, currents). Test seam.</summary>
    internal int WindowMetadataCount =>
        _windowNames.Count + _windowDesktops.Count + _openers.Count + _activePane.Count + _current.Count;

    /// <summary>
    /// Drops what an EMPTY window kept — its name, desktop, active pane, and the session currents
    /// that pointed at it. Window numbers are never reused, so nothing else ever removed these and
    /// every window a daemon made stayed in five maps for its lifetime. The opener link (and the
    /// session's current, keyed by its root) survives while a live window was opened from this one:
    /// it is how that window finds its session (<see cref="RootWindow"/>). Dropping the link walks
    /// up, since the opener may now be prunable too.
    /// </summary>
    private void PruneIfEmpty(int window)
    {
        lock (_windowLock)
        {
            var w = window;
            for (var hops = 0; hops < 64; hops++)
            {
                if (_byProcess.Values.Any(p => p.Window == w)) return;
                _windowNames.TryRemove(w, out _);
                _windowDesktops.TryRemove(w, out _);
                _activePane.TryRemove(w, out _);
                foreach (var kv in _current)
                    if (kv.Value == w) _current.TryRemove(kv);
                if (_openers.Values.Contains(w)) return; // still a link in a live window's chain
                _current.TryRemove(w, out _);
                if (!_openers.TryRemove(w, out var opener)) return;
                w = opener;
            }
        }
    }
}
