using BeagleTerm.Store;

namespace BeagleTerm.Layout;

/// <summary>
/// Authoritative owner of the desktop layout (desktops, their ordering, the
/// active desktop, and each desktop's process membership + foreground).
///
/// Per the tmux-like architecture, layout state lives on the backend, not the
/// GUI. The frontend issues intent commands (create/close/rename/reorder/
/// setActive/setForeground/addProcess/removeProcess) and renders the full
/// <see cref="LayoutSnapshot"/> that this service broadcasts after every change.
///
/// State is held in memory as the source of truth and mirrored to
/// <see cref="SessionStore"/> for durability across app restarts. The local
/// SessionServer is an ephemeral child process, so durability must live with
/// the GUI-side .NET layer rather than the session server.
/// </summary>
public sealed partial class LayoutService
{
    private readonly SessionStore _store;
    private readonly object _lock = new();

    // Ordered authoritative model. List index == sort order.
    private readonly List<DesktopEntry> _desktops = new();

    // The active desktop is PER PROCESS. Two GUIs over one sessions.db (the documented default:
    // dev backend plus installed app) each show their own tab; the store's is_active column is
    // only what a fresh process adopts on its first load. Load therefore never overwrites a
    // non-null in-memory value while that desktop is still an attached row, and PersistLocked
    // only rewrites is_active when THIS process's choice changed — otherwise every mutation in
    // one process flipped the other's active tab, and they ping-ponged.
    private string? _activeDesktopId;

    // The active id as this instance last agreed it with the store. PersistLocked compares
    // against it: equal means leave is_active alone, different means this process changed its
    // mind and the store should say so.
    private string? _persistedActiveDesktopId;

    // Ids this instance EXPLICITLY removed since the last persist. PersistLocked deletes exactly
    // these and nothing else — see its remarks for why "absent from my in-memory list" is not
    // evidence that a row should go.
    private readonly HashSet<string> _removedDesktopIds = new();
    private readonly HashSet<string> _removedProcessIds = new();

    // There is no change event. Every mutation used to raise one with a FULL snapshot, which
    // EventBridge serialized — every editor draft included — as a `desktop:layout` broadcast that
    // nothing in the frontend consumed: every layout mutation is optimistic-local plus a granular
    // command, and a mutation that needs the backend's contents gets an explicit reply
    // (`desktop:reattached`). A debounced editor-draft persist paid for that snapshot on every
    // keystroke pause.

    private readonly Action<string>? _log;

    /// <param name="keepsAWindowTab">
    /// Whether this store, on its own, guarantees an attached desktop — true for the GUI's own layout,
    /// which IS the window. A daemon's store passes false: it holds one host's desktops, the window
    /// shows every host's, and "the window always has a tab" can only be decided where all of them
    /// are seen (the frontend's close, the GUI backend's restore). Each daemon enforcing it alone is
    /// what brought a fresh "Desktop N" back on a host the moment its last desktop was closed or shut
    /// down, while the window still had tabs from other hosts. A replacement the window names on a
    /// detach is still created.
    /// </param>
    public LayoutService(SessionStore store, Action<string>? log = null, bool keepsAWindowTab = true)
    {
        _store = store;
        _log = log;
        _keepsAWindowTab = keepsAWindowTab;
        Load();
    }

    private readonly bool _keepsAWindowTab;

    private sealed class DesktopEntry
    {
        public required string Id { get; init; }
        public required string Name { get; set; }
        public DateTime CreatedAt { get; init; }
        public string? ForegroundProcessId { get; set; }
        public List<DesktopProcess> Processes { get; } = new();
        public DesktopLayout? Layout { get; set; }
        /// <summary>When this desktop stopped being a tab, or null while it is one.</summary>
        public DateTime? DetachedAt { get; set; }
        /// <summary>What was live and blocked in it when it was closed; null while it is a tab.</summary>
        public DesktopCloseSummary? CloseSummary { get; set; }
        /// <summary>The desktop's home machine (<see cref="DesktopHomeHost"/>); null until its first terminal.</summary>
        public string? HomeHostKey { get; set; }
        /// <summary>The layout file it was opened from (<see cref="OpenDesktop"/>); null for any other.</summary>
        public OpenedLayout? OpenedLayout { get; init; }
        /// <summary>
        /// The <c>is_active</c> flag as last read from (or written to) the store. Written back
        /// unchanged when this process's active desktop has not moved, so a persist never
        /// clobbers another process's choice.
        /// </summary>
        public bool StoredIsActive { get; set; }
        /// <summary>Everything this desktop displays besides its processes, keyed by attachment id.</summary>
        public Dictionary<string, DesktopAttachment> Attachments { get; } = new();
    }

    /// <summary>
    /// Ensures the entry has a tile layout. Absent one (fresh desktop, or a
    /// pre-migration desktop with no <c>layout_json</c>), synthesize the default
    /// single-stream center canvas so the GUI renders exactly as it does today.
    /// The stream surface id is derived from the desktop id so it is stable across
    /// reloads.
    /// </summary>
    private static DesktopLayout EnsureLayout(DesktopEntry d)
    {
        if (d.Layout is not null) return d.Layout;
        var streamSurfaceId = $"stream-{d.Id}";
        d.Layout = new DesktopLayout(
            new CanvasLayout("left", null, null),
            LayoutPresets.BuildDefault(streamSurfaceId),
            new CanvasLayout("right", null, null),
            new List<SurfaceRef>(),
            "center");
        return d.Layout;
    }

    // -- Read -----------------------------------------------------------------

    /// <summary>
    /// Returns the current layout snapshot, ensuring at least one desktop exists
    /// so the GUI always has something to render after a fresh install.
    /// </summary>
    public LayoutSnapshot GetLayout()
    {
        lock (_lock)
        {
            // Read durable truth from the store rather than trusting the in-memory
            // model. The dev/Photino host shares one LayoutService across many
            // overlapping WebSocket connections; a lingering connection's snapshot
            // or a reset on another connection can leave the in-memory model out of
            // step with SQLite. SQLite (written through by every mutation) is the
            // single source of truth, so restore always reflects it.
            Load();
            EnsureAtLeastOneDesktop();
            return SnapshotLocked();
        }
    }

    /// <summary>
    /// The desktops this store holds, exactly as stored. Unlike <see cref="GetLayout"/> it never
    /// creates one: a daemon that owns desktops for several clients must list zero when none were
    /// made, not mint a "Desktop 1" for whoever asked first.
    /// </summary>
    public LayoutSnapshot ListDesktops()
    {
        lock (_lock)
        {
            Load();
            return SnapshotLocked();
        }
    }

    // -- Desktop mutations ----------------------------------------------------

    /// <summary>
    /// Creates a desktop and makes it active. An optional <paramref name="id"/>
    /// lets the GUI supply a client-generated id so it can render the new desktop
    /// optimistically and have the subsequent broadcast reconcile in place
    /// (matching by id) rather than producing a duplicate. A duplicate id is a
    /// no-op create that still activates the existing desktop.
    /// </summary>
    public string CreateDesktop(string? name, string? id = null)
    {
        lock (_lock)
        {
            Load();
            if (id is not null && _desktops.FirstOrDefault(d => d.Id == id) is { } existing)
            {
                // A detached desktop is not a tab, so it cannot be the active one: that would be
                // active-but-invisible. Reattaching is a separate, explicit act; here the active
                // marker is left where it is (and normalised onto an attached desktop).
                if (existing.DetachedAt is null)
                    _activeDesktopId = id;
                EnsureAtLeastOneAttachedDesktop();
                PersistLocked();
                return id;
            }

            id ??= Guid.NewGuid().ToString("N");
            var resolvedName = string.IsNullOrWhiteSpace(name) ? NextDesktopName() : name!;
            _desktops.Add(new DesktopEntry
            {
                Id = id,
                Name = resolvedName,
                CreatedAt = DateTime.UtcNow,
            });
            _activeDesktopId = id;
            PersistLocked();
            return id;
        }
    }

    /// <summary>
    /// Adds a whole desktop, everything on it included, in one write: it is there complete or not at all. When
    /// <paramref name="desktop"/> names the layout file it comes from and a desktop opened from that file exists, closed ones
    /// included, nothing is added and that desktop is the answer, unless <paramref name="another"/> copy was asked for.
    /// Looked up and added under one lock, so of two that open a file at once one makes the desktop and the other is given it.
    /// </summary>
    public (string Id, bool Added) OpenDesktop(Desktop desktop, IReadOnlyList<DesktopProcess> processes,
        IReadOnlyList<DockColumn>? dockColumns, IReadOnlyList<DesktopAttachment> attachments, bool another)
    {
        lock (_lock)
        {
            Load();
            if (!another && desktop.OpenedLayout is { } file
                && _desktops.Where(d => d.OpenedLayout == file).OrderBy(d => d.DetachedAt is not null).FirstOrDefault() is { } open)
                return (open.Id, false);

            var before = CaptureLocked();
            var entry = new DesktopEntry
            {
                Id = desktop.Id,
                Name = desktop.Name,
                CreatedAt = desktop.CreatedAt,
                OpenedLayout = desktop.OpenedLayout,
            };
            entry.Processes.AddRange(processes.Select(p => p with { DesktopId = entry.Id }));
            entry.ForegroundProcessId = processes.FirstOrDefault(p => p.IsForeground)?.Id ?? processes.FirstOrDefault()?.Id;
            entry.HomeHostKey = processes.Select(DesktopHomeHost.KeyOf).FirstOrDefault(k => k is not null);
            if (dockColumns is { Count: > 0 }) entry.Layout = EnsureLayout(entry) with { DockColumns = [.. dockColumns] };
            var shown = attachments.Select(a => a with { DesktopId = entry.Id }).ToList();
            foreach (var a in shown) entry.Attachments[a.AttachmentId] = a;
            ApplyCliMarksLocked(entry);
            _desktops.Add(entry);
            try { PersistLocked(attachmentWrites: shown.Select(a => (a, entry.Id)).ToList()); }
            catch
            {
                RestoreLocked(before);
                throw;
            }
            return (entry.Id, true);
        }
    }

    /// <summary>
    /// The user starts a waiting terminal: its command becomes what the tile runs and no longer waits. The desktop it is on,
    /// whether it waited, and whether its command, waiting or started, is another than the one <paramref name="shown"/> to the
    /// user, which starts nothing; null for a process no desktop has.
    /// </summary>
    public (string DesktopId, bool Started, bool Changed)? StartWaiting(string processId, IReadOnlyList<string> shown)
    {
        lock (_lock)
        {
            Load();
            foreach (var d in _desktops)
            {
                var idx = d.Processes.FindIndex(p => p.Id == processId);
                if (idx < 0) continue;
                var p = d.Processes[idx];
                var command = p.Waiting is { Count: > 0 } ? p.Waiting : [p.Command ?? "", .. p.Args ?? []];
                if (!command.SequenceEqual(shown, StringComparer.Ordinal)) return (d.Id, false, true);
                if (p.Waiting is not { Count: > 0 } waiting) return (d.Id, false, false);
                d.Processes[idx] = p with { Command = waiting[0], Args = [.. waiting.Skip(1)], Waiting = null };
                try { PersistLocked(d.Id); }
                catch
                {
                    d.Processes[idx] = p;
                    throw;
                }
                return (d.Id, true, false);
            }
            return null;
        }
    }

    /// <summary>
    /// Detaches a desktop: it stops being a tab and keeps everything else. Its processes,
    /// attachments and layout stay exactly as they were, and its sessions keep running in the
    /// daemon — this is the tmux detach, and <see cref="ReattachDesktop"/> undoes it.
    ///
    /// <para>
    /// This is what closing a tab does now. It used to DELETE the desktop, which left its sessions
    /// running with nothing pointing at them: work you could neither see nor stop. Ending work is
    /// <see cref="ShutdownDesktop"/>, which is deliberate and separate.
    /// </para>
    /// </summary>
    /// <param name="replacementId">
    /// The id (and <paramref name="replacementName"/>) of the desktop the GUI already rendered to
    /// stand in when this was its last tab. Without it the backend mints its own replacement and
    /// the GUI — which does not consume the layout broadcast — is left with an id the backend
    /// never heard of, or with no desktop at all.
    /// </param>
    /// <param name="closeSummary">
    /// What was live and blocked in the desktop as it closed, counted by the GUI (the only side
    /// that holds activity state). Kept on the row and returned with the detached list, so the
    /// Closed-here row can say what was going on there. A repeat detach keeps the first one, as it
    /// keeps the first detach time: the second close of a desktop that is already away saw nothing.
    /// </param>
    public void DetachDesktop(string id, string? replacementId = null, string? replacementName = null,
        DesktopCloseSummary? closeSummary = null)
    {
        lock (_lock)
        {
            Load();
            var idx = _desktops.FindIndex(d => d.Id == id);
            if (idx < 0 || _desktops[idx].DetachedAt is not null) return;

            _desktops[idx].DetachedAt = DateTime.UtcNow;
            _desktops[idx].CloseSummary = closeSummary;
            HandOverActiveLocked(id, idx);

            // A desktop still exists here — it is only detached — so this creates one to show
            // when the last VISIBLE desktop goes away, rather than when the last row does.
            EnsureAttachedDesktopWith(
                replacementId is not null && _desktops.All(d => d.Id != replacementId) ? replacementId : null,
                replacementName);
            PersistLocked();
        }
    }

    /// <summary>
    /// Brings a detached desktop back as a tab, with everything it had.
    /// </summary>
    /// <returns>
    /// True only when the desktop actually went detached → attached. False for an unknown id and
    /// for a desktop that is already a tab. The caller must not report a reattach that did not
    /// happen: the frontend rebuilds the tab from the <c>desktop:reattached</c> reply, and doing
    /// that for a desktop that was never detached replaces a live tab with a restore of itself.
    /// Use <see cref="IsKnownDesktop"/> to tell the two false cases apart.
    /// </returns>
    public bool ReattachDesktop(string id)
    {
        lock (_lock)
        {
            // Reload first: the desktop may have been detached by another connection, and this
            // instance's in-memory model would not know it exists.
            Load();
            var entry = _desktops.FirstOrDefault(d => d.Id == id);
            if (entry is null || entry.DetachedAt is null) return false;

            entry.DetachedAt = null;
            // The summary described the desktop while it was away. Back as a tab, its children are
            // live again and are read from the page; a stale "was working" must not outlive that.
            entry.CloseSummary = null;
            _activeDesktopId = id;
            PersistLocked();
            return true;
        }
    }

    /// <summary>True when a desktop row with this id exists, attached or detached.</summary>
    public bool IsKnownDesktop(string id)
    {
        lock (_lock)
        {
            Load();
            return _desktops.Any(d => d.Id == id);
        }
    }

    /// <summary>
    /// Removes a desktop and everything recorded against it — the rows only. The caller is
    /// responsible for having ended the work first: on a daemon that is <c>desktop.shutdown</c>
    /// itself (<c>DesktopWorkStop</c>), which stops what the rows record before calling this. An
    /// expected snapshot prevents forgetting work added during the stop.
    /// </summary>
    public void ShutdownDesktop(string id, DesktopSnapshot? expected = null)
    {
        lock (_lock)
        {
            Load();
            var idx = _desktops.FindIndex(d => d.Id == id);
            if (idx < 0) return;

            if (expected is not null)
            {
                var current = SnapshotLocked().Desktops.First(d => d.Id == id);
                // Only NEW work counts (DesktopStopNames.GainedWork): a payload change on a binding
                // — an editor's draft ticking over while the user keeps typing during the stop — is
                // not new work and must not fail the shutdown.
                if (DesktopStopNames.GainedWork(current, expected))
                    throw new InvalidOperationException("Desktop work changed during shutdown");
            }

            var before = CaptureLocked();
            var wasPending = !_removedDesktopIds.Add(id);
            _desktops.RemoveAt(idx);
            try
            {
                HandOverActiveLocked(id, idx);
                EnsureAtLeastOneAttachedDesktop();
                PersistLocked();
            }
            catch when (_removedDesktopIds.Contains(id))
            {
                // Still pending means the delete never committed. Undo the whole mutation: left
                // as it was, the desktop was gone from memory AND queued, so the next unrelated
                // persist deleted it — after desktop:shutdown had told the user it was kept.
                RestoreLocked(before);
                if (!wasPending) _removedDesktopIds.Remove(id);
                throw;
            }
        }
    }

    /// <summary>What a removal changes in memory, so a failed persist can put it back.</summary>
    private sealed record MemoryState(List<DesktopEntry> Desktops, string? ActiveDesktopId,
        List<(DesktopEntry Entry, List<DesktopProcess> Processes, string? Foreground)> Processes);

    private MemoryState CaptureLocked() => new(
        [.. _desktops],
        _activeDesktopId,
        [.. _desktops.Select(d => (d, d.Processes.ToList(), d.ForegroundProcessId))]);

    private void RestoreLocked(MemoryState state)
    {
        _desktops.Clear();
        _desktops.AddRange(state.Desktops);
        _activeDesktopId = state.ActiveDesktopId;
        foreach (var (entry, processes, foreground) in state.Processes)
        {
            entry.Processes.Clear();
            entry.Processes.AddRange(processes);
            entry.ForegroundProcessId = foreground;
        }
    }

    /// <summary>
    /// Moves the active marker off a desktop that is going away, onto the nearest ATTACHED one.
    /// Landing on a detached desktop would make it active without making it visible.
    /// </summary>
    private void HandOverActiveLocked(string id, int idx)
    {
        if (_activeDesktopId != id) return;

        var attached = _desktops.Where(d => d.DetachedAt is null).ToList();
        if (attached.Count == 0)
        {
            _activeDesktopId = null;
            return;
        }

        var newIdx = Math.Min(idx, attached.Count - 1);
        _activeDesktopId = attached[newIdx].Id;
    }

    public void RenameDesktop(string id, string name)
    {
        lock (_lock)
        {
            Load();
            var entry = _desktops.FirstOrDefault(d => d.Id == id);
            if (entry is null || string.IsNullOrWhiteSpace(name)) return;
            entry.Name = name;
            PersistLocked(id);
        }
    }

    /// <summary>
    /// <see cref="RenameDesktop"/>, if the name is one of <paramref name="seen"/>: compared and set in one step. <c>Was</c>: the name it had.
    /// </summary>
    public (bool Found, string? Was, bool Renamed) RenameDesktopIf(string id, IReadOnlyCollection<string> seen, string name)
    {
        lock (_lock)
        {
            Load();
            if (_desktops.FirstOrDefault(d => d.Id == id) is not { } entry) return (false, null, false);
            var was = entry.Name;
            if (string.IsNullOrWhiteSpace(name) || was == name || !seen.Contains(was)) return (true, was, false);
            entry.Name = name;
            try { PersistLocked(id); }
            catch
            {
                // Not renamed: the same change comes again, and must not find its name here already.
                entry.Name = was;
                throw;
            }
            return (true, was, true);
        }
    }

    /// <summary>
    /// The user's choice of a desktop's home machine (<c>Desktop → Home machine…</c>): the only act that changes it once
    /// its first terminal set it. Answers whether the desktop exists and the key was acceptable.
    /// </summary>
    public bool SetHomeHost(string id, string homeHostKey)
    {
        if (!DesktopHomeHost.IsValidKey(homeHostKey)) return false;
        lock (_lock)
        {
            Load();
            var entry = _desktops.FirstOrDefault(d => d.Id == id);
            if (entry is null) return false;
            entry.HomeHostKey = homeHostKey;
            _store.SetDesktopHomeHost(id, homeHostKey);
            return true;
        }
    }

    /// <summary>
    /// Reorders a desktop from one index to another (drag-and-drop).
    ///
    /// <para>
    /// The indices are positions among ATTACHED desktops — the tabs — because that is the list the
    /// GUI shows and drags within. Detached desktops keep their slots in the full ordering, so a
    /// drag among the tabs never silently moves something the user could not see.
    /// </para>
    /// </summary>
    public void ReorderDesktop(int fromIndex, int toIndex)
    {
        lock (_lock)
        {
            Load();
            if (fromIndex == toIndex) return;

            var attached = _desktops.Where(d => d.DetachedAt is null).ToList();
            if (fromIndex < 0 || fromIndex >= attached.Count) return;
            if (toIndex < 0 || toIndex >= attached.Count) return;

            var moved = attached[fromIndex];
            attached.RemoveAt(fromIndex);
            attached.Insert(toIndex, moved);

            // Write the reordered tabs back into the attached slots of the full list, leaving
            // every detached desktop exactly where it was.
            var next = 0;
            for (var i = 0; i < _desktops.Count; i++)
                if (_desktops[i].DetachedAt is null)
                    _desktops[i] = attached[next++];

            PersistLocked();
        }
    }

    public void SetActiveDesktop(string id)
    {
        lock (_lock)
        {
            Load();
            if (_activeDesktopId == id) return;
            var entry = _desktops.FirstOrDefault(d => d.Id == id);
            // A detached desktop is not a tab; making it active would make it active-but-invisible.
            // Same rule HandOverActiveLocked and EnsureAtLeastOneAttachedDesktop apply.
            if (entry is null || entry.DetachedAt is not null) return;
            _activeDesktopId = id;
            PersistLocked();
        }
    }

    // -- Process membership ---------------------------------------------------

    /// <summary>
    /// Adds (or updates) a process within a desktop. If a process with the same
    /// id already exists on any desktop it is moved/updated in place.
    /// </summary>
    public void AddProcess(string desktopId, DesktopProcess process)
    {
        (string DaemonProcessId, IReadOnlyList<string>? Tags)? bound = null;
        AddProcessLocked(desktopId, process, ref bound);
        if (bound is { } b) RaiseRowBound(b.DaemonProcessId, b.Tags);
    }

    private void AddProcessLocked(string desktopId, DesktopProcess process, ref (string, IReadOnlyList<string>?)? bound)
    {
        lock (_lock)
        {
            Load();
            var target = _desktops.FirstOrDefault(d => d.Id == desktopId);
            if (target is null) return;

            if (_desktops.FirstOrDefault(d => d.Id != desktopId && d.Processes.Any(p => p.Id == process.Id)) is { } elsewhere)
                RefuseShellMove(elsewhere, process.Id);

            // Remove any existing copy (possibly on a different desktop). A copy found on some
            // OTHER desktop means this call moved it — that other desktop's own row set changed
            // too, so the persist below must cover it, not just the target.
            var movedFromOtherDesktop = false;
            DesktopProcess? prior = null;
            foreach (var d in _desktops)
            {
                prior ??= d.Processes.FirstOrDefault(p => p.Id == process.Id);
                if (d.Processes.RemoveAll(p => p.Id == process.Id) > 0 && d.Id != desktopId)
                    movedFromOtherDesktop = true;
            }

            // A waiting command, its folder and its host are the layout's until the user's Start (StartWaiting): a re-add
            // neither starts nor replaces it.
            if (prior?.Waiting is not null && process.DaemonProcessId is null)
                process = process with
                {
                    Command = prior.Command, Args = null, Waiting = prior.Waiting,
                    Cwd = prior.Cwd, SourceKind = prior.SourceKind, SourceUri = prior.SourceUri,
                };

            // A re-add that does not carry the daemon linkage (the frontend re-sends a process
            // for a move or a rename) must not erase it: it is the only evidence restore has for
            // whether a desktop-level PTY still lives. Same rule as RecordAttachment.
            var stored = process with
            {
                DesktopId = desktopId,
                DaemonProcessId = process.DaemonProcessId ?? prior?.DaemonProcessId,
                // ...except when the re-add names a DIFFERENT daemon process without saying which
                // daemon spawned it. The remembered instance id belongs to the old process, and
                // kept beside the new one it would let restore "prove" a restart or an exit
                // against the wrong daemon. Cleared, it reads as "cannot prove a restart" — the
                // same rule UpdateProcess applies.
                DaemonInstanceId = process.DaemonInstanceId
                    ?? (process.DaemonProcessId is not null && process.DaemonProcessId != prior?.DaemonProcessId
                        ? null
                        : prior?.DaemonInstanceId),
                SessionKey = process.SessionKey ?? prior?.SessionKey,
                Args = process.Args ?? prior?.Args,
                // One that has a command of its own, or a process, was started: kept beside either, it would offer to
                // start a second one.
                Waiting = process.Args is null && process.DaemonProcessId is null && prior is not { Args: not null }
                    ? process.Waiting ?? prior?.Waiting : null,
                // A re-add (rename, restore) never says where the process is shown; only
                // SetPlacement does. Dropping it here would undock a process on every rename.
                Placement = process.Placement ?? prior?.Placement,
                // Only the daemon writes tags (SetTagsForDaemonProcess); a re-add keeps them.
                Tags = process.Tags ?? prior?.Tags,
                // A re-add (a move, a restore) that does not say where the name came from keeps
                // what was recorded: a chosen name must not turn back into an automatic one.
                NameSource = ProcessNameSources.Normalize(process.NameSource) ?? prior?.NameSource,
                // A re-add that does not say where the process is keeps the last place reported.
                Place = ProcessPlaces.Normalize(process.Place) ?? prior?.Place,
                // The CLI mark and a machine shell's console are the layout's own (CliRoles, the console
                // ops): a re-add from the window never says them, and must not clear them.
                IsCli = process.IsCli || (prior?.IsCli ?? false),
                ConsoleOf = process.ConsoleOf ?? prior?.ConsoleOf,
                Console = process.Console ?? prior?.Console,
            };
            target.Processes.Add(stored);
            // The desktop's first terminal names its home machine, for good: nothing later moves it (DesktopHomeHost).
            target.HomeHostKey ??= DesktopHomeHost.KeyOf(stored);
            // A desktop's first console becomes its CLI as it is added (a new desktop's first shell).
            ApplyCliMarksLocked(target);
            if (stored.DaemonProcessId is { Length: > 0 } dpid && dpid != prior?.DaemonProcessId)
                bound = (dpid, stored.Tags);

            if (stored.IsForeground || target.ForegroundProcessId is null)
                target.ForegroundProcessId = stored.Id;
            // Any later one is a machine of that CLI, whoever adds it: there is no second command window.
            CarryShellsLocked(target);
            if (stored.ConsoleOf is { Length: > 0 } console && target.ForegroundProcessId == stored.Id)
                target.ForegroundProcessId = console;

            // A re-add onto another desktop is how the frontend moves a process: what the process
            // runs inline goes with it, in the same transaction (see CarryOwnedSessionsLocked).
            var carried = CarryOwnedSessionsLocked(process.Id, target);

            if (movedFromOtherDesktop || carried.Count > 0)
            {
                try
                {
                    PersistLocked(attachmentWrites: carried);
                }
                catch
                {
                    UncarryLocked(carried, target);
                    throw;
                }
            }
            else
                PersistLocked(desktopId);
        }
    }

    /// <summary>
    /// Moves every SESSION attachment <paramref name="processId"/> owns onto <paramref name="target"/>
    /// in memory, and answers what moved (with the desktop each came from) so the caller can write
    /// them in its persist transaction or put them back.
    ///
    /// <para>
    /// A session attachment — an inline PTY, an <c>acp</c>/<c>claude</c> (or legacy <c>copilot</c>) chat — is
    /// work running INSIDE its owner process's tab. Left behind on the old desktop after a move, it
    /// was still that desktop's to stop: shutting the old desktop down killed a claude block that
    /// was now on screen somewhere else. Bindings (widget, editor, viewer, task, browser, panes) are
    /// the desktop's own furniture and stay: an editor's id even names its desktop.
    /// </para>
    /// </summary>
    private List<(DesktopAttachment Moved, string FromDesktopId)> CarryOwnedSessionsLocked(
        string processId, DesktopEntry target)
    {
        var carried = new List<(DesktopAttachment, string)>();
        foreach (var d in _desktops)
        {
            if (d.Id == target.Id) continue;
            foreach (var a in d.Attachments.Values
                         .Where(a => a.OwnerProcessId == processId && DesktopAttachmentKinds.IsSession(a.Kind))
                         .ToList())
            {
                d.Attachments.Remove(a.AttachmentId);
                var moved = a with { DesktopId = target.Id };
                target.Attachments[a.AttachmentId] = moved;
                carried.Add((moved, d.Id));
            }
        }
        return carried;
    }

    /// <summary>Undoes <see cref="CarryOwnedSessionsLocked"/> after a persist that did not commit.</summary>
    private void UncarryLocked(List<(DesktopAttachment Moved, string FromDesktopId)> carried, DesktopEntry target)
    {
        foreach (var (moved, fromId) in carried)
        {
            target.Attachments.Remove(moved.AttachmentId);
            if (_desktops.FirstOrDefault(d => d.Id == fromId) is { } from)
                from.Attachments[moved.AttachmentId] = moved with { DesktopId = fromId };
        }
    }

    /// <summary>
    /// The desktop that records <paramref name="processId"/> as one of its processes, or null.
    /// </summary>
    private DesktopEntry? OwnerDesktopLocked(string? processId) =>
        string.IsNullOrEmpty(processId) ? null : _desktops.FirstOrDefault(d => d.Processes.Any(p => p.Id == processId));

    /// <summary>
    /// Repair at load: a session attachment whose owner process is recorded on ANOTHER desktop was
    /// stranded there (by a move made before moves carried attachments, or a writer that did not
    /// know of the move), and a shutdown of the desktop it no longer belongs to would stop it — and
    /// deleting that desktop would cascade its row away. It is moved to its owner's desktop, written
    /// through, and logged. Runs on every load because every read and mutation loads first, so no
    /// snapshot ever shows the misfiled row; it costs one pass and writes only when it finds one.
    ///
    /// <para>
    /// Conservative: a row with no owner, or whose owner is on no desktop here (removed, or living
    /// on another host), is left exactly where it is — restore's adoption owns those. A failed write
    /// is logged and leaves the rows as stored; the next load tries again.
    /// </para>
    /// </summary>
    private void RepairStrandedAttachmentsLocked()
    {
        List<(DesktopAttachment Moved, string FromDesktopId)>? repaired = null;
        foreach (var d in _desktops)
        {
            foreach (var a in d.Attachments.Values.ToList())
            {
                if (!DesktopAttachmentKinds.IsSession(a.Kind)) continue;
                var owner = OwnerDesktopLocked(a.OwnerProcessId);
                if (owner is null || owner.Id == d.Id) continue;
                d.Attachments.Remove(a.AttachmentId);
                var moved = a with { DesktopId = owner.Id };
                owner.Attachments[a.AttachmentId] = moved;
                (repaired ??= []).Add((moved, d.Id));
            }
        }
        if (repaired is null) return;
        try
        {
            _store.InTransaction(() =>
            {
                foreach (var (moved, _) in repaired) _store.UpsertDesktopAttachment(moved);
            });
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[LayoutService] stranded attachment repair failed: {ex.GetType().Name}");
            return;
        }
        foreach (var (moved, fromId) in repaired)
            _log?.Invoke($"[LayoutService] moved stranded {moved.Kind} attachment {moved.AttachmentId} "
                + $"from desktop {fromId} to desktop {moved.DesktopId}, where its owner process "
                + $"{moved.OwnerProcessId} is");
    }

    /// <summary>
    /// Records that a desktop displays an attachment, so restore can bring it back. Idempotent per
    /// attachment id — a re-record (after a reattach, or a panel changing state) refreshes it.
    ///
    /// <para>
    /// One method for every kind. The layout does not interpret <paramref name="kind"/> beyond
    /// storing it, and does not interpret <paramref name="payload"/> at all: teaching it about one
    /// kind's fields is what previously produced a <c>command</c> column that a widget panel has no
    /// answer for, and a <c>daemon_instance_id</c> that only sessions can fill in.
    /// </para>
    /// <para>
    /// Written straight through to the store rather than folded into
    /// <see cref="PersistLocked"/>: the layout persist is a full rewrite of desktop
    /// membership, and these attachments churn on their own (spawn/exit) cadence.
    /// </para>
    /// </summary>
    /// <param name="kind">
    /// Which restore path this attachment belongs to. Never guess it: a row restored through the
    /// wrong path is looked up in an id-space that does not contain it, comes back "not found",
    /// and is silently forgotten — the exact failure this linkage exists to prevent.
    /// </param>
    /// <param name="daemonInstanceId">
    /// The daemon that owns this session right now. Restore compares it against the daemon it is
    /// then talking to, which is the only way to tell a session that exited on its own from one
    /// killed by a daemon restart — see <see cref="DesktopAttachment.DaemonInstanceId"/>. Null for
    /// kinds that own no daemon resource.
    /// </param>
    /// <param name="payload">
    /// Kind-specific state as a JSON object string, opaque here. A widget panel puts its
    /// repository binding in it; a PTY needs nothing.
    /// </param>
    public void RecordAttachment(
        string desktopId, string attachmentId, string kind,
        string? command = null, string? ownerProcessId = null,
        string? sourceKind = null, string? sourceUri = null,
        string? daemonInstanceId = null, string? payload = null)
    {
        lock (_lock)
        {
            // Reload only on a miss. An attachment on a desktop this instance had not seen yet
            // (created over another connection, or by another process) was silently dropped before
            // a miss reloaded — but a FULL reload on every record (every process, attachment and
            // layout row of every desktop) is what this path paid on each debounced editor-draft
            // save. The write below is a single-row upsert keyed by the attachment, so a stale
            // in-memory view of the OTHER desktops cannot clobber anything.
            var d = _desktops.FirstOrDefault(x => x.Id == desktopId);
            if (d is null)
            {
                Load();
                d = _desktops.FirstOrDefault(x => x.Id == desktopId);
            }
            if (d is null) return;

            // A session lives where its owner process is. A re-record naming the desktop the process
            // was moved away from (a chat rebinding with the desktop id it was born under) would
            // otherwise strand it there again, for a shutdown of that desktop to stop.
            var kindOrDefault = string.IsNullOrEmpty(kind) ? DesktopAttachmentKinds.Pty : kind;
            if (DesktopAttachmentKinds.IsSession(kindOrDefault)
                && OwnerDesktopLocked(ownerProcessId) is { } ownerDesktop && ownerDesktop.Id != d.Id)
            {
                d = ownerDesktop;
                desktopId = ownerDesktop.Id;
            }

            // Wherever it was recorded before, it is on exactly one desktop now.
            DesktopAttachment? prior = null;
            foreach (var other in _desktops)
                if (other.Attachments.Remove(attachmentId, out var found)) prior ??= found;

            var attachment = new DesktopAttachment
            {
                AttachmentId = attachmentId,
                DesktopId = desktopId,
                OwnerProcessId = ownerProcessId,
                Command = command,
                SourceKind = sourceKind,
                SourceUri = sourceUri,
                Kind = kindOrDefault,
                // Never downgrade a known owner to null on a re-record: a later update that omits
                // it would otherwise erase the evidence restore needs.
                DaemonInstanceId = daemonInstanceId ?? prior?.DaemonInstanceId,
                // Same reasoning for the payload: a re-record that only means to refresh the
                // owner must not blank out the binding a widget panel needs to come back.
                PayloadJson = payload ?? prior?.PayloadJson,
                CreatedAt = prior?.CreatedAt ?? DateTime.UtcNow,
            };

            d.Attachments[attachmentId] = attachment;
            _store.UpsertDesktopAttachment(attachment);
        }
    }

    /// <summary>
    /// Drops an attachment's desktop linkage — it exited, was closed, or a reattach found it gone.
    /// Kind-agnostic (attachment ids are unique across kinds). Safe to call for an unknown id.
    /// </summary>
    public void ForgetAttachment(string attachmentId)
    {
        lock (_lock)
        {
            // No reload: the delete is keyed by the attachment id alone, and dropping it from the
            // in-memory view (wherever it is) is all the model needs.
            foreach (var d in _desktops)
                d.Attachments.Remove(attachmentId);

            _store.DeleteDesktopAttachment(attachmentId);
        }
    }

    public void RemoveProcess(string processId)
    {
        lock (_lock)
        {
            Load();
            var before = CaptureLocked();
            var wasPending = _removedProcessIds.Contains(processId);
            var changed = false;
            (string ConsoleId, string HostKey)? closed = null;
            foreach (var d in _desktops)
            {
                if (d.Processes.FirstOrDefault(p => p.Id == processId) is not { } removed) continue;
                d.Processes.Remove(removed);
                closed ??= DropShellLocked(d, removed);
                changed = true;
                _removedProcessIds.Add(processId);
                if (d.ForegroundProcessId == processId)
                    d.ForegroundProcessId = d.Processes.Count > 0 ? d.Processes[0].Id : null;
            }
            if (!changed) return;
            try
            {
                PersistLocked();
            }
            catch when (_removedProcessIds.Contains(processId))
            {
                // Not committed: put the process back and drop the pending delete, or the next
                // unrelated persist removes it (see ShutdownDesktop).
                RestoreLocked(before);
                if (!wasPending) _removedProcessIds.Remove(processId);
                throw;
            }
            if (closed is { } machine)
                _store.SettleWaitingConsoleCommands(machine.ConsoleId, machine.HostKey, ConsoleQueueStates.Cancelled, "machine-closed", DateTime.UtcNow);
        }
    }

    /// <summary>
    /// Moves a process to another desktop in ONE write: removing it here and adding it there were two
    /// requests another client could interleave. Everything recorded about the process travels with
    /// it (daemon linkage, args, placement). The source desktop's foreground hands over as a removal
    /// would. Returns the desktop it came from, or null when the process or the target is unknown;
    /// moving onto the desktop it is already on is a no-op that still answers its desktop.
    /// </summary>
    public string? MoveProcess(string processId, string toDesktopId)
    {
        lock (_lock)
        {
            Load();
            var target = _desktops.FirstOrDefault(d => d.Id == toDesktopId);
            if (target is null) return null;
            var source = _desktops.FirstOrDefault(d => d.Processes.Any(p => p.Id == processId));
            if (source is null) return null;
            if (source.Id == target.Id) return source.Id;

            RefuseShellMove(source, processId);
            var before = CaptureLocked();
            var moving = source.Processes.First(p => p.Id == processId);
            source.Processes.RemoveAll(p => p.Id == processId);
            if (source.ForegroundProcessId == processId)
                source.ForegroundProcessId = source.Processes.Count > 0 ? source.Processes[0].Id : null;
            target.Processes.Add(moving with { DesktopId = target.Id, IsForeground = false });
            target.ForegroundProcessId ??= moving.Id;
            var carried = CarryOwnedSessionsLocked(processId, target);
            try
            {
                PersistLocked(attachmentWrites: carried);
            }
            catch
            {
                UncarryLocked(carried, target);
                RestoreLocked(before);
                throw;
            }
            return source.Id;
        }
    }

    /// <summary>
    /// Sets where a process is shown (pane or drawer) and its pinned size. Null
    /// <paramref name="size"/> / <paramref name="pinned"/> keep what was recorded. Returns the
    /// process's desktop, or null when the process is unknown.
    /// <para>
    /// It moves nothing in the desktop's process list. That order is the user's: a click on a docked
    /// card undocks it, and only a drag or a move command changes where an item stands.
    /// </para>
    /// </summary>
    /// <param name="column">
    /// The dock column it sits in (<see cref="DockColumns"/>), or null to leave it; the caller has
    /// checked it is one of the desktop's columns (<see cref="DockColumnsOf"/>).
    /// </param>
    public string? SetPlacement(string processId, string? kind, int? size = null, bool? pinned = null, string? column = null)
    {
        lock (_lock)
        {
            Load();
            foreach (var d in _desktops)
            {
                var idx = d.Processes.FindIndex(p => p.Id == processId);
                if (idx < 0) continue;
                var p = d.Processes[idx];
                var prior = p.Placement ?? new ProcessPlacement(ProcessPlacement.Pane);
                var next = new ProcessPlacement(
                    ProcessPlacement.IsKnownKind(kind) ? kind! : prior.Kind,
                    size ?? prior.Size,
                    pinned ?? prior.Pinned,
                    column ?? prior.Column);
                if (next == p.Placement) return d.Id;
                d.Processes[idx] = p with { Placement = next };
                PersistLocked(d.Id);
                return d.Id;
            }
            return null;
        }
    }

    /// <summary>
    /// The dock columns of <paramref name="desktopId"/> (<see cref="DockColumns.Resolve"/>: the
    /// default single preview column when it never set any), or null for an unknown desktop.
    /// </summary>
    public IReadOnlyList<DockColumn>? DockColumnsOf(string desktopId)
    {
        lock (_lock)
        {
            Load();
            var d = _desktops.FirstOrDefault(x => x.Id == desktopId);
            return d is null ? null : DockColumns.Resolve(EnsureLayout(d).DockColumns);
        }
    }

    /// <summary>
    /// Sets a desktop's dock columns, in order. The caller has validated them
    /// (<see cref="DockColumns.Validate"/>). A process whose column is no longer among them moves to
    /// the first column — it is never undocked or lost because its column was removed — and that is
    /// written here, so every reader sees the same column without re-deciding it. False for an
    /// unknown desktop.
    /// </summary>
    public bool SetDockColumns(string desktopId, IReadOnlyList<DockColumn> columns)
    {
        lock (_lock)
        {
            Load();
            var d = _desktops.FirstOrDefault(x => x.Id == desktopId);
            if (d is null) return false;
            var next = columns.ToList();
            d.Layout = EnsureLayout(d) with { DockColumns = next };
            var ids = next.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
            for (var i = 0; i < d.Processes.Count; i++)
            {
                var p = d.Processes[i];
                if (p.Placement is { Column: { } col } placement && !ids.Contains(col))
                    d.Processes[i] = p with { Placement = placement with { Column = null } };
            }
            PersistLocked(d.Id);
            return true;
        }
    }

    public void SetForeground(string desktopId, string processId)
    {
        lock (_lock)
        {
            Load();
            var target = _desktops.FirstOrDefault(d => d.Id == desktopId);
            if (target is null) return;
            if (target.Processes.FirstOrDefault(p => p.Id == processId) is not { } asked) return;
            // A machine shell is never in front: its console is.
            if (asked.ConsoleOf is { Length: > 0 } console && target.Processes.Any(p => p.Id == console)) processId = console;
            if (target.ForegroundProcessId == processId) return;
            target.ForegroundProcessId = processId;
            PersistLocked(desktopId);
        }
    }

    /// <summary>
    /// Updates mutable fields of a process (state, pid, cwd, sessionManager
    /// linkage is GUI-side so not stored here). No-op if the process is unknown.
    ///
    /// <para>
    /// A desktop-level PTY learns its daemon linkage only after it is added — the daemon's
    /// process id arrives with <c>process:spawned</c> — so <paramref name="daemonProcessId"/>,
    /// <paramref name="daemonInstanceId"/> and <paramref name="sessionKey"/> are set here. Null
    /// leaves a field as it was; nothing here can clear one (a restart hands the tile a NEW
    /// process id, it never takes the old one away without replacing it).
    /// </para>
    /// </summary>
    public void UpdateProcess(
        string processId, string? state = null, int? pid = null, string? cwd = null,
        string? daemonProcessId = null, string? daemonInstanceId = null, string? sessionKey = null,
        string? name = null, string? command = null, string? nameSource = null, string? place = null)
    {
        (string DaemonProcessId, IReadOnlyList<string>? Tags)? bound = null;
        lock (_lock)
        {
            Load();
            foreach (var d in _desktops)
            {
                var idx = d.Processes.FindIndex(p => p.Id == processId);
                if (idx < 0) continue;
                var p = d.Processes[idx];
                if (daemonProcessId is { Length: > 0 } && daemonProcessId != p.DaemonProcessId)
                    bound = (daemonProcessId, p.Tags);
                d.Processes[idx] = p with
                {
                    // A rename is the user's: it used to stay in the frontend alone, so the
                    // process came back under its old name on every reload.
                    Name = string.IsNullOrWhiteSpace(name) ? p.Name : name,
                    // Said by the caller, never inferred: a Rename says "user"; a browser panel's
                    // page title updates the name and says nothing, so it stays as it was.
                    NameSource = ProcessNameSources.Normalize(nameSource) ?? p.NameSource,
                    State = state ?? p.State,
                    Pid = pid ?? p.Pid,
                    // A command that waits runs nothing that could change folder: it starts in the one it is shown with.
                    Cwd = p.Waiting is not null && daemonProcessId is not { Length: > 0 } ? p.Cwd : cwd ?? p.Cwd,
                    DaemonProcessId = daemonProcessId ?? p.DaemonProcessId,
                    // A new daemon process id comes from whichever daemon spawned it; an instance
                    // id recorded against the OLD process would claim the wrong owner, so a new
                    // process id without an instance id clears it ("cannot prove a restart").
                    DaemonInstanceId = daemonInstanceId
                        ?? (daemonProcessId is not null && daemonProcessId != p.DaemonProcessId
                            ? null
                            : p.DaemonInstanceId),
                    SessionKey = sessionKey ?? p.SessionKey,
                    // Something runs in it now: nothing waits.
                    Waiting = daemonProcessId is { Length: > 0 } ? null : p.Waiting,
                    // What the process shows changes under it only for a view process: a browser
                    // tile's row command is the address it is on, and follows every navigation.
                    Command = string.IsNullOrEmpty(command) ? p.Command : command,
                    // The last place the window saw it in; a call that says nothing keeps it.
                    Place = ProcessPlaces.Normalize(place) ?? p.Place,
                };
                PersistLocked(d.Id);
                break;
            }
        }
        if (bound is { } b) RaiseRowBound(b.DaemonProcessId, b.Tags);
    }

    // -- Tags (the daemon's: docs/features/events.md) --------------------------------------------

    /// <summary>
    /// Raised, outside the lock, when a row is bound to a daemon process it was not bound to before
    /// (a spawn recorded, a restart's new process), with the tags the row holds (null for none). The
    /// daemon gives them back to the process and mirrors the result here; a GUI's layout leaves it unset.
    /// </summary>
    public Action<string, IReadOnlyList<string>?>? RowBound { get; set; }

    private void RaiseRowBound(string daemonProcessId, IReadOnlyList<string>? tags)
    {
        try { RowBound?.Invoke(daemonProcessId, tags); }
        catch (Exception ex) { _log?.Invoke($"[LayoutService] RowBound failed: {ex.GetType().Name}"); }
    }

    /// <summary>
    /// Records a live daemon process's tags on every row bound to it, so they outlast the process and
    /// its daemon. Empty clears them. Returns whether any row changed.
    /// </summary>
    public bool SetTagsForDaemonProcess(string daemonProcessId, IReadOnlyList<string> tags)
    {
        IReadOnlyList<string>? next = tags.Count == 0 ? null : tags.ToArray();
        lock (_lock)
        {
            Load();
            var changed = false;
            foreach (var d in _desktops)
            {
                var dirty = false;
                for (var i = 0; i < d.Processes.Count; i++)
                {
                    var p = d.Processes[i];
                    if (p.DaemonProcessId != daemonProcessId) continue;
                    if ((p.Tags ?? []).SequenceEqual(next ?? [])) continue;
                    d.Processes[i] = p with { Tags = next };
                    dirty = true;
                }
                if (!dirty) continue;
                PersistLocked(d.Id);
                changed = true;
            }
            return changed;
        }
    }

    /// <summary>
    /// Clears all desktops from both memory and the backing store. Used by the
    /// closeAllSessions / E2E reset path so the next <see cref="GetLayout"/>
    /// starts fresh with a single default desktop. Keeps the authoritative
    /// in-memory model in sync with the cleared store (otherwise restore would
    /// return stale desktops held only in memory).
    /// </summary>
    public void Clear()
    {
        lock (_lock)
        {
            _desktops.Clear();
            _activeDesktopId = null;
            _persistedActiveDesktopId = null;
            // The store is wiped wholesale below, so there is nothing left to delete row by row.
            _removedDesktopIds.Clear();
            _removedProcessIds.Clear();
            _store.ClearAllDesktops();
        }
    }

    // -- Internals ------------------------------------------------------------

    /// <summary>
    /// Rebuilds the in-memory model from the store. Every public mutation calls this first: the
    /// store is shared by every LayoutService over the same <c>sessions.db</c> — overlapping
    /// WebSocket connections in one process, and separate processes (the dev backend and an
    /// installed app share one database by default) — so what this instance last saw is not what
    /// is there now. Layouts are a handful of rows; re-reading them is cheaper than being wrong.
    /// Pending explicit removals are kept: they are this instance's intent, not the store's state.
    ///
    /// <para>
    /// The active desktop is the one exception to "the store wins": it is per process. A non-null
    /// in-memory value survives the reload as long as that desktop is still an attached row; the
    /// store's <c>is_active</c> is adopted only when this instance has no value yet (first load)
    /// or its remembered desktop has since been detached or shut down.
    /// </para>
    /// </summary>
    private void Load()
    {
        lock (_lock)
        {
            var remembered = _activeDesktopId;
            string? storedActive = null;

            // One snapshot read, three statements, however many desktops there are. This used to
            // be 3N+1 queries (each desktop's processes, layout blob and attachments separately)
            // and it runs before EVERY mutation.
            var rows = _store.ReadLayoutRows();
            _desktops.Clear();
            foreach (var (d, layoutJson) in rows.Desktops)
            {
                var entry = new DesktopEntry
                {
                    Id = d.Id,
                    Name = d.Name,
                    CreatedAt = d.CreatedAt,
                    DetachedAt = d.DetachedAt,
                    CloseSummary = DesktopCloseSummary.FromJson(d.CloseSummaryJson),
                    StoredIsActive = d.IsActive,
                    HomeHostKey = d.HomeHostKey,
                    OpenedLayout = d.OpenedLayout,
                };
                foreach (var p in rows.Processes[d.Id])
                {
                    entry.Processes.Add(p);
                    if (p.IsForeground) entry.ForegroundProcessId = p.Id;
                }
                // The migration's backfill (schema 24): a desktop recorded before its home was stored takes its oldest
                // surviving terminal's host once, written at once and on its own, so the next Load reads it back instead
                // of deriving it again from whatever terminal is oldest by then.
                if (entry.HomeHostKey is null && DesktopHomeHost.Backfill(entry.Processes) is { } backfilled)
                {
                    entry.HomeHostKey = backfilled;
                    _store.SetDesktopHomeHost(entry.Id, backfilled);
                }
                if (entry.ForegroundProcessId is null && entry.Processes.Count > 0)
                    entry.ForegroundProcessId = entry.Processes[0].Id;
                entry.Layout = LayoutJson.Deserialize(layoutJson);
                foreach (var attachment in rows.Attachments[d.Id])
                    entry.Attachments[attachment.AttachmentId] = attachment;
                _desktops.Add(entry);

                if (d.IsActive) storedActive = d.Id;
            }

            RepairStrandedAttachmentsLocked();
            AssignClisLocked();
            CarryStoredShellsLocked();

            _activeDesktopId = ResolveActiveAfterLoad(remembered, storedActive);
            // Agreeing with the store means there is nothing to write back for it; anything else
            // is a choice this process made, which PersistLocked will record.
            if (_activeDesktopId == storedActive)
                _persistedActiveDesktopId = storedActive;
        }
    }

    private string? ResolveActiveAfterLoad(string? remembered, string? storedActive)
    {
        if (remembered is not null && IsAttachedLocked(remembered)) return remembered;
        if (storedActive is not null && IsAttachedLocked(storedActive)) return storedActive;
        // Same fallback as before: something to render, normalised onto an attached desktop by
        // EnsureAtLeastOneAttachedDesktop where the caller needs that guarantee.
        var firstAttached = _desktops.FirstOrDefault(d => d.DetachedAt is null);
        return firstAttached?.Id ?? (_desktops.Count > 0 ? _desktops[0].Id : null);
    }

    private bool IsAttachedLocked(string id)
        => _desktops.Any(d => d.Id == id && d.DetachedAt is null);

    private void EnsureAtLeastOneDesktop() => EnsureAtLeastOneAttachedDesktop();

    /// <summary>
    /// Guarantees the GUI always has a desktop to render.
    ///
    /// <para>
    /// The test is on ATTACHED desktops, not on rows. Detaching the last tab leaves rows behind —
    /// that is the whole point of detaching — so a row-count test would hand the user an empty
    /// window with their desktops sitting invisibly in the database. It also refuses to make a
    /// detached desktop active, which would be active-but-not-visible.
    /// </para>
    /// </summary>
    private void EnsureAtLeastOneAttachedDesktop() => EnsureAttachedDesktopWith(null, null);

    private void EnsureAttachedDesktopWith(string? replacementId, string? replacementName)
    {
        var attached = _desktops.Where(d => d.DetachedAt is null).ToList();
        if (attached.Count == 0 && !_keepsAWindowTab && replacementId is null)
        {
            // One host's store with nothing attached: nothing is active here, and nothing is made.
            if (_activeDesktopId is not null)
            {
                _activeDesktopId = null;
                PersistLocked();
            }
            return;
        }
        if (attached.Count > 0)
        {
            if (_activeDesktopId is null || attached.All(d => d.Id != _activeDesktopId))
            {
                _activeDesktopId = attached[0].Id;
                // Without this, the reassignment lives only in memory: PersistLocked compares
                // against _persistedActiveDesktopId, so the next scoped persist elsewhere in this
                // process sees no active-id change and never rewrites is_active — the store keeps
                // pointing at a desktop this process no longer considers active (e.g. one that
                // just got detached), and a fresh instance loading from the store lands on it too.
                PersistLocked();
            }
            return;
        }

        var id = replacementId ?? Guid.NewGuid().ToString("N");
        _desktops.Add(new DesktopEntry
        {
            Id = id,
            Name = string.IsNullOrWhiteSpace(replacementName) ? NextDesktopName() : replacementName!,
            CreatedAt = DateTime.UtcNow,
        });
        _activeDesktopId = id;
        PersistLocked();
    }

    private string NextDesktopName()
    {
        var existing = _desktops.Select(d => d.Name).ToHashSet();
        var n = _desktops.Count + 1;
        while (existing.Contains($"Desktop {n}")) n++;
        return $"Desktop {n}";
    }

    private LayoutSnapshot SnapshotLocked()
    {
        var desktops = new List<DesktopSnapshot>(_desktops.Count);
        for (var i = 0; i < _desktops.Count; i++)
        {
            var d = _desktops[i];
            var procs = new List<ProcessSnapshot>(d.Processes.Count);
            var cli = CliRoles.Assign(d.Processes);
            for (var j = 0; j < d.Processes.Count; j++)
            {
                var p = d.Processes[j];
                procs.Add(new ProcessSnapshot(
                    p.Id, p.Name, p.Type, p.Command, p.ConnectionProfileId,
                    p.SourceKind, p.SourceUri, p.Cwd, p.State,
                    p.Id == d.ForegroundProcessId, j,
                    p.DaemonProcessId, p.DaemonInstanceId, p.SessionKey, p.Args, p.Placement, p.Tags,
                    p.NameSource, p.Place,
                    CliRoles.RoleOf(p, cli.CliId), p.ConsoleOf, p.Id == cli.CliId ? p.Console : null, p.Waiting));
            }
            // One list, ordered by creation. The kind rides along so restore can dispatch; this
            // is the only place the ordering is established, and the frontend relies on it (an
            // agent restore picks the most recently created live chat).
            var attachments = d.Attachments.Values
                .OrderBy(a => a.CreatedAt)
                .Select(a => new AttachmentSnapshot(
                    a.AttachmentId,
                    string.IsNullOrEmpty(a.Kind) ? DesktopAttachmentKinds.Pty : a.Kind,
                    a.OwnerProcessId, a.Command, a.SourceKind, a.SourceUri,
                    a.DaemonInstanceId, a.PayloadJson))
                .ToList();
            desktops.Add(new DesktopSnapshot(
                d.Id, d.Name, i, d.Id == _activeDesktopId,
                d.ForegroundProcessId, d.CreatedAt, procs,
                EnsureLayout(d), attachments, d.DetachedAt, d.CloseSummary,
                DockColumns.Resolve(EnsureLayout(d).DockColumns), cli.NeedsCli, d.HomeHostKey, d.OpenedLayout));
        }
        return new LayoutSnapshot(desktops, _activeDesktopId);
    }

    /// <summary>
    /// Mirrors the in-memory model to SessionStore: upserts every desktop and process this
    /// instance holds, then deletes ONLY what a mutation on this instance explicitly removed.
    ///
    /// <para>
    /// This used to be a full rewrite that deleted every row absent from the in-memory list —
    /// cascading to <c>desktop_attachments</c>. Two processes over one database (the documented
    /// default: dev backend plus installed app) therefore erased each other's desktops on every
    /// mutation, because each one's list only ever held what it had loaded itself. Absence from
    /// this instance's model is not evidence a row should go; an explicit Shutdown/Remove is.
    /// </para>
    /// <para>
    /// <c>is_active</c> follows the same principle. It is rewritten only when this process's
    /// active desktop changed since it last agreed with the store; otherwise each row's stored
    /// flag is written back as read, so a rename here cannot switch the tab in another GUI.
    /// </para>
    /// </summary>
    /// <summary>
    /// Writes the in-memory model back to the store.
    /// </summary>
    /// <param name="mutatedDesktopId">
    /// The one desktop this mutation touched, when it touched exactly one.
    ///
    /// <para>
    /// Persisting ALL desktops from this process's <see cref="Load"/> snapshot is a
    /// read-modify-write over rows the mutation never looked at, so an interleaved Load/Persist in
    /// a second process (the documented default: dev backend plus installed app over one
    /// sessions.db) loses that process's update to an unrelated desktop. Same class as the delete
    /// race, just human-paced. Naming the mutated desktop narrows the write to the row that
    /// actually changed, so a rename here cannot clobber a rename there.
    /// </para>
    /// <para>
    /// Null still means "write everything", and it is the honest answer for the mutations that
    /// genuinely span desktops: create/detach/shutdown/reorder change the ordering of every row,
    /// and any active-marker change rewrites <c>is_active</c> across the set. Those narrow the
    /// race but cannot escape it.
    /// </para>
    /// </param>
    /// <param name="attachmentWrites">
    /// Attachment rows a move carried to another desktop, written in the same transaction as the
    /// process rows so a process and the work it runs never land on different desktops.
    /// </param>
    private void PersistLocked(string? mutatedDesktopId = null,
        IReadOnlyList<(DesktopAttachment Moved, string FromDesktopId)>? attachmentWrites = null)
    {
        var activeChanged = _activeDesktopId != _persistedActiveDesktopId;

        // A scoped write is only sound when nothing set-wide is in flight: the active marker
        // moving rewrites every row, and a pending removal has to be flushed with them.
        var scoped = mutatedDesktopId is not null
            && !activeChanged
            && _removedDesktopIds.Count == 0
            && _removedProcessIds.Count == 0;

        // One transaction for the whole write. A set-wide persist is a statement per desktop, per
        // process and per removal; without it a throw partway (a locked database, a constraint)
        // left the rows already reached committed — sort order renumbered for the first few
        // desktops only, or is_active set on the new tab and not yet cleared on the old one.
        //
        // What this instance remembers about the store (StoredIsActive, the pending removals,
        // the persisted active id) is updated only after the commit, for the same reason: a
        // rolled-back write must leave the removals still pending and the flags as last read.
        var writtenActive = new List<(DesktopEntry Entry, bool IsActive)>();
        _store.InTransaction(() =>
        {
            for (var i = 0; i < _desktops.Count; i++)
            {
                var d = _desktops[i];
                if (scoped && d.Id != mutatedDesktopId) continue;
                var isActive = activeChanged ? d.Id == _activeDesktopId : d.StoredIsActive;
                _store.UpsertDesktop(new Desktop
                {
                    Id = d.Id,
                    Name = d.Name,
                    SortOrder = i,
                    IsActive = isActive,
                    CreatedAt = d.CreatedAt,
                    UpdatedAt = DateTime.UtcNow,
                    DetachedAt = d.DetachedAt,
                    CloseSummaryJson = d.CloseSummary?.ToJson(),
                    HomeHostKey = d.HomeHostKey,
                    OpenedLayout = d.OpenedLayout,
                });
                writtenActive.Add((d, isActive));
                _store.SetDesktopLayoutJson(d.Id, LayoutJson.Serialize(EnsureLayout(d)));

                for (var j = 0; j < d.Processes.Count; j++)
                {
                    var p = d.Processes[j];
                    _store.UpsertDesktopProcess(p with
                    {
                        DesktopId = d.Id,
                        IsForeground = p.Id == d.ForegroundProcessId,
                        SortOrder = j,
                    });
                }
            }

            foreach (var processId in _removedProcessIds)
                _store.DeleteDesktopProcess(processId);

            foreach (var desktopId in _removedDesktopIds)
                _store.DeleteDesktop(desktopId);

            if (attachmentWrites is not null)
                foreach (var (moved, _) in attachmentWrites)
                    _store.UpsertDesktopAttachment(moved);
        });

        foreach (var (entry, isActive) in writtenActive)
            entry.StoredIsActive = isActive;
        _removedProcessIds.Clear();
        _removedDesktopIds.Clear();

        if (activeChanged) _persistedActiveDesktopId = _activeDesktopId;
    }
}
