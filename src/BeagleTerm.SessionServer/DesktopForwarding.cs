using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Layout;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Edits of desktops this daemon does not own, passed on through the BeagleTerm window.
///
/// <para>
/// Daemons never talk to each other: they have no trust relationship, and building one is a mesh
/// this tool does not need. The only component that reaches every host is the GUI. So a CLI on
/// buildhost2 that names a desktop the Windows daemon owns asks buildhost2's daemon to <c>desktop.forward</c>
/// it; the daemon hands it to ONE attached window as <c>desktop.forwardRequested</c>; the window's
/// backend performs it on the owner and answers <c>desktop.forwardResult</c>. With no window attached
/// it fails, naming the owner when a window has told this daemon who that is
/// (<c>desktop.directory</c> — kept in memory only, replaced whole on every publish, and stale the
/// moment the window is gone, which is why it only ever NAMES an owner and never routes).
/// </para>
///
/// <para>
/// <b>One directory per window, merged by desktop id.</b> Every page of a GUI backend is a window
/// (each has its own desktop backend), and so is a second computer's GUI. The directory used to be
/// ONE list that each publish replaced whole and no departure cleared, so it was whatever window
/// had spoken last — a page long since reloaded included. Now each window's publish replaces only
/// its own list; the directory is their union, the latest publish deciding a desktop both report,
/// and a window that leaves takes its list with it — unless it was the last one, whose list stays
/// so an edit made with no window attached can still name the owner.
/// </para>
/// </summary>
internal sealed class DesktopForwarding(DesktopChangeFeed feed)
{
    internal const int MaxPending = 64;
    internal const int MaxDirectoryDesktops = 1024;
    internal const int MaxDirectoryProcesses = 8192;
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>A desktop another host owns, as the window reported it.</summary>
    internal sealed record DirectoryEntry(string Id, string Name, string Owner, bool Detached,
        IReadOnlyList<DirectoryProcess> Processes);

    internal sealed record DirectoryProcess(string Id, string? DaemonProcessId, string Name);

    /// <summary>What the window answered. <see cref="Reason"/> is one of a fixed set (see <see cref="Reasons"/>).</summary>
    internal sealed record Answer(bool Ok, JsonElement? Result, string? Reason, string? Owner);

    /// <summary>The reasons a window may give, and the fixed text each is reported with.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Reasons = new Dictionary<string, string>
    {
        ["not-found"] = "No connected host has that desktop or process",
        ["ambiguous"] = "More than one desktop or process matches; use its id",
        ["unreachable"] = "The host that owns it could not be reached",
        ["refused"] = "The host that owns it refused the edit",
        ["unsupported"] = "That edit cannot be forwarded",
        ["timeout"] = "The BeagleTerm window did not answer in time",
        ["window-gone"] = "The BeagleTerm window closed before answering",
        ["busy"] = "Too many forwarded edits are waiting",
        ["no-window"] = "That desktop is not on this host, and no BeagleTerm window is attached to forward the edit",
    };

    private readonly ConcurrentDictionary<string, (string Window, TaskCompletionSource<Answer> Done)> _pending = new();
    private readonly object _directoryGate = new();
    private readonly Dictionary<string, (long Seq, IReadOnlyList<DirectoryEntry> Entries)> _byWindow = new(StringComparer.Ordinal);
    private long _directorySeq;
    private volatile IReadOnlyList<DirectoryEntry> _directory = [];

    public IReadOnlyList<DirectoryEntry> Directory => _directory;

    /// <summary>Replaces what <paramref name="windowId"/> reported; the directory is every window's, merged.</summary>
    public void SetDirectory(string windowId, IReadOnlyList<DirectoryEntry> entries)
    {
        lock (_directoryGate)
        {
            _byWindow[windowId] = (++_directorySeq, entries);
            RebuildDirectory();
        }
    }

    private void RebuildDirectory()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var merged = new List<DirectoryEntry>();
        foreach (var (_, (_, entries)) in _byWindow.OrderByDescending(kv => kv.Value.Seq))
            foreach (var e in entries)
                if (merged.Count < MaxDirectoryDesktops && seen.Add(e.Id)) merged.Add(e);
        _directory = merged;
    }

    /// <summary>
    /// Who owns the desktop or process a reference names, from the directory: exact id, a process's
    /// daemon id, then a unique name (case-insensitive), then a unique id prefix. Null when unknown
    /// or ambiguous: naming the wrong host is worse than naming none.
    /// </summary>
    public string? OwnerOf(string? desktopRef, string? processRef)
    {
        var dir = _directory;
        if (!string.IsNullOrEmpty(processRef))
        {
            var procs = dir.SelectMany(d => d.Processes.Select(p => new ProcHit(d.Owner, p))).ToList();
            var (m, hits) = DesktopReference.Resolve(procs, processRef, x => x.P.Id, x => x.P.Name, x => x.P.DaemonProcessId);
            if (m == DesktopReferenceMatch.One) return hits[0].Owner;
        }
        if (!string.IsNullOrEmpty(desktopRef))
        {
            var (m, hits) = DesktopReference.Resolve(dir, desktopRef, x => x.Id, x => x.Name);
            if (m == DesktopReferenceMatch.One) return hits[0].Owner;
        }
        return null;
    }

    private sealed record ProcHit(string Owner, DirectoryProcess P);

    /// <summary>
    /// Hands a request to one window and waits for its answer. Null when no window took it (the
    /// caller's "no window attached").
    /// </summary>
    public async Task<Answer?> ForwardAsync(Func<string, object> payloadFor, TimeSpan timeout, CancellationToken ct)
    {
        if (_pending.Count >= MaxPending) return new Answer(false, null, "busy", null);
        var forwardId = Guid.NewGuid().ToString("N");
        var done = new TaskCompletionSource<Answer>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Registered before it is sent: a fast window must find its entry.
        _pending[forwardId] = ("", done);
        try
        {
            var window = feed.NotifyOneWindow("desktop.forwardRequested", payloadFor(forwardId));
            if (window is null) return null;
            _pending[forwardId] = (window, done);
            try
            {
                return await done.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return new Answer(false, null, "timeout", null);
            }
        }
        finally
        {
            _pending.TryRemove(forwardId, out _);
        }
    }

    /// <summary>Settles a forward. Only the window it was handed to may answer it.</summary>
    public bool Complete(string windowClientId, string forwardId, Answer answer) =>
        _pending.TryGetValue(forwardId, out var p) && p.Window == windowClientId && p.Done.TrySetResult(answer);

    /// <summary>A window that goes away answers everything it was handed: it never will.</summary>
    public void ForgetWindow(string clientId)
    {
        foreach (var (_, p) in _pending)
            if (p.Window == clientId) p.Done.TrySetResult(new Answer(false, null, "window-gone", null));
        lock (_directoryGate)
        {
            // The last window's list stays (it only ever names an owner); any other leaves with it.
            if (_byWindow.Count > 1 && _byWindow.Remove(clientId)) RebuildDirectory();
        }
    }
}
