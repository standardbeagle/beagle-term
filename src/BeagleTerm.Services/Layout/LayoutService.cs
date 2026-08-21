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
public sealed class LayoutService
{
    private readonly SessionStore _store;
    private readonly object _lock = new();

    // Ordered authoritative model. List index == sort order.
    private readonly List<DesktopEntry> _desktops = new();
    private string? _activeDesktopId;

    /// <summary>
    /// Raised after any mutation with the full current layout snapshot.
    /// The handler bridges this to the <c>desktop:layout</c> broadcast.
    /// </summary>
    public event EventHandler<LayoutSnapshot>? LayoutChanged;

    public LayoutService(SessionStore store)
    {
        _store = store;
        Load();
    }

    private sealed class DesktopEntry
    {
        public required string Id { get; init; }
        public required string Name { get; set; }
        public DateTime CreatedAt { get; init; }
        public string? ForegroundProcessId { get; set; }
        public List<DesktopProcess> Processes { get; } = new();
        public DesktopLayout? Layout { get; set; }
        /// <summary>Inline PTY sessions displayed on this desktop, keyed by session id.</summary>
        public Dictionary<string, DesktopPtySession> PtySessions { get; } = new();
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
            if (id is not null && _desktops.Any(d => d.Id == id))
            {
                _activeDesktopId = id;
                PersistLocked();
                RaiseLocked();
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
            RaiseLocked();
            return id;
        }
    }

    public void CloseDesktop(string id)
    {
        lock (_lock)
        {
            var idx = _desktops.FindIndex(d => d.Id == id);
            if (idx < 0) return;

            _desktops.RemoveAt(idx);

            if (_activeDesktopId == id)
            {
                if (_desktops.Count > 0)
                {
                    var newIdx = Math.Min(idx, _desktops.Count - 1);
                    _activeDesktopId = _desktops[newIdx].Id;
                }
                else
                {
                    _activeDesktopId = null;
                }
            }

            EnsureAtLeastOneDesktop();
            PersistLocked();
            RaiseLocked();
        }
    }

    public void RenameDesktop(string id, string name)
    {
        lock (_lock)
        {
            var entry = _desktops.FirstOrDefault(d => d.Id == id);
            if (entry is null || string.IsNullOrWhiteSpace(name)) return;
            entry.Name = name;
            PersistLocked();
            RaiseLocked();
        }
    }

    /// <summary>Reorders a desktop from one index to another (drag-and-drop).</summary>
    public void ReorderDesktop(int fromIndex, int toIndex)
    {
        lock (_lock)
        {
            if (fromIndex == toIndex) return;
            if (fromIndex < 0 || fromIndex >= _desktops.Count) return;
            if (toIndex < 0 || toIndex >= _desktops.Count) return;

            var moved = _desktops[fromIndex];
            _desktops.RemoveAt(fromIndex);
            _desktops.Insert(toIndex, moved);
            PersistLocked();
            RaiseLocked();
        }
    }

    public void SetActiveDesktop(string id)
    {
        lock (_lock)
        {
            if (_activeDesktopId == id) return;
            if (_desktops.All(d => d.Id != id)) return;
            _activeDesktopId = id;
            PersistLocked();
            RaiseLocked();
        }
    }

    // -- Process membership ---------------------------------------------------

    /// <summary>
    /// Adds (or updates) a process within a desktop. If a process with the same
    /// id already exists on any desktop it is moved/updated in place.
    /// </summary>
    public void AddProcess(string desktopId, DesktopProcess process)
    {
        lock (_lock)
        {
            var target = _desktops.FirstOrDefault(d => d.Id == desktopId);
            if (target is null) return;

            // Remove any existing copy (possibly on a different desktop).
            foreach (var d in _desktops)
                d.Processes.RemoveAll(p => p.Id == process.Id);

            var stored = process with { DesktopId = desktopId };
            target.Processes.Add(stored);

            if (stored.IsForeground || target.ForegroundProcessId is null)
                target.ForegroundProcessId = stored.Id;

            PersistLocked();
            RaiseLocked();
        }
    }

    /// <summary>
    /// Records that a desktop displays a live session, so restore can reattach it. Idempotent
    /// per session id — a re-record (e.g. after a reattach) just refreshes the owner/source.
    ///
    /// <para>
    /// Despite the name it covers both attachment kinds, selected by <paramref name="kind"/>:
    /// <c>pty</c> for an inline PTY (the original case, and the default so every existing caller
    /// and every pre-migration row keeps its meaning) and <c>acp</c> / <c>copilot</c> for an
    /// agent chat. They share the table because they need exactly the same four facts — which
    /// desktop, which owning process, which host, what it was started as. The name is kept
    /// because renaming it would touch the store, the wire payload and the migration for no
    /// behavioural gain; <see cref="LayoutService.SnapshotLocked"/> is where the two kinds part
    /// company, into <c>PtySessions</c> and <c>AgentSessions</c>.
    /// </para>
    /// <para>
    /// Written straight through to the store rather than folded into
    /// <see cref="PersistLocked"/>: the layout persist is a full rewrite of desktop
    /// membership, and these attachments churn on their own (spawn/exit) cadence.
    /// </para>
    /// </summary>
    /// <param name="kind">
    /// Which id-space this session belongs to. Never guess it: a row restored through the wrong
    /// path is looked up in an id-space that does not contain it, comes back "not found", and is
    /// silently forgotten — the exact failure this linkage exists to prevent.
    /// </param>
    /// <param name="daemonInstanceId">
    /// The daemon that owns this session right now. Restore compares it against the daemon it is
    /// then talking to, which is the only way to tell a session that exited on its own from one
    /// killed by a daemon restart — see <see cref="DesktopPtySession.DaemonInstanceId"/>.
    /// </param>
    public void RecordPtySession(
        string desktopId, string sessionId, string command,
        string? ownerProcessId, string? sourceKind, string? sourceUri,
        string kind = "pty", string? daemonInstanceId = null)
    {
        lock (_lock)
        {
            var d = _desktops.FirstOrDefault(x => x.Id == desktopId);
            if (d is null)
            {
                // The in-memory model goes stale whenever another WebSocket connection
                // mutated the layout (the dev/Photino host shares one LayoutService
                // across overlapping connections) — GetLayout reloads for exactly this
                // reason. Without the reload a PTY on a desktop this instance had not
                // seen yet was silently dropped and never restored.
                Load();
                d = _desktops.FirstOrDefault(x => x.Id == desktopId);
                if (d is null) return;
            }

            var attachment = new DesktopPtySession
            {
                SessionId = sessionId,
                DesktopId = desktopId,
                OwnerProcessId = ownerProcessId,
                Command = command,
                SourceKind = sourceKind,
                SourceUri = sourceUri,
                Kind = string.IsNullOrEmpty(kind) ? "pty" : kind,
                // Never downgrade a known owner to null on a re-record: a later update that omits
                // it would otherwise erase the evidence restore needs.
                DaemonInstanceId = daemonInstanceId
                    ?? (d.PtySessions.TryGetValue(sessionId, out var prior) ? prior.DaemonInstanceId : null),
                CreatedAt = d.PtySessions.TryGetValue(sessionId, out var existing)
                    ? existing.CreatedAt
                    : DateTime.UtcNow,
            };

            d.PtySessions[sessionId] = attachment;
            _store.UpsertDesktopPtySession(attachment);
            RaiseLocked();
        }
    }

    /// <summary>
    /// Drops a session's desktop linkage — it exited, was killed, or the reattach found it gone.
    /// Kind-agnostic (session ids are unique across both), so it serves
    /// <c>desktop:forgetPtySession</c> and <c>desktop:forgetAgentSession</c> alike. Safe to call
    /// for an unknown session id.
    /// </summary>
    public void ForgetPtySession(string sessionId)
    {
        lock (_lock)
        {
            var removed = false;
            foreach (var d in _desktops)
                if (d.PtySessions.Remove(sessionId)) removed = true;

            _store.DeleteDesktopPtySession(sessionId);
            if (removed) RaiseLocked();
        }
    }

    public void RemoveProcess(string processId)
    {
        lock (_lock)
        {
            var changed = false;
            foreach (var d in _desktops)
            {
                var removed = d.Processes.RemoveAll(p => p.Id == processId) > 0;
                if (!removed) continue;
                changed = true;
                if (d.ForegroundProcessId == processId)
                    d.ForegroundProcessId = d.Processes.Count > 0 ? d.Processes[0].Id : null;
            }
            if (!changed) return;
            PersistLocked();
            RaiseLocked();
        }
    }

    public void SetForeground(string desktopId, string processId)
    {
        lock (_lock)
        {
            var target = _desktops.FirstOrDefault(d => d.Id == desktopId);
            if (target is null) return;
            if (target.Processes.All(p => p.Id != processId)) return;
            if (target.ForegroundProcessId == processId) return;
            target.ForegroundProcessId = processId;
            PersistLocked();
            RaiseLocked();
        }
    }

    /// <summary>
    /// Updates mutable fields of a process (state, pid, cwd, sessionManager
    /// linkage is GUI-side so not stored here). No-op if the process is unknown.
    /// </summary>
    public void UpdateProcess(string processId, string? state = null, int? pid = null, string? cwd = null)
    {
        lock (_lock)
        {
            foreach (var d in _desktops)
            {
                var idx = d.Processes.FindIndex(p => p.Id == processId);
                if (idx < 0) continue;
                var p = d.Processes[idx];
                d.Processes[idx] = p with
                {
                    State = state ?? p.State,
                    Pid = pid ?? p.Pid,
                    Cwd = cwd ?? p.Cwd,
                };
                PersistLocked();
                RaiseLocked();
                return;
            }
        }
    }

    /// <summary>
    /// Replaces the entire layout from a bulk snapshot. Used during the
    /// migration window and for explicit "restore from this layout" flows.
    /// The incoming order is authoritative.
    /// </summary>
    public void ReplaceLayout(IReadOnlyList<DesktopInput> desktops, string? activeDesktopId)
    {
        lock (_lock)
        {
            // Build the new model in a LOCAL list first; only swap it in once the
            // whole build succeeds. A clear-then-rebuild that throws partway (e.g.
            // a malformed process) would otherwise leave the authoritative model
            // empty and lose the layout — exactly the kind of silent data loss this
            // service must not produce.
            var rebuilt = new List<DesktopEntry>(desktops.Count);
            foreach (var d in desktops)
            {
                var entry = new DesktopEntry
                {
                    Id = d.Id,
                    Name = d.Name,
                    CreatedAt = DateTime.UtcNow,
                };
                foreach (var p in d.Processes)
                {
                    entry.Processes.Add(p with { DesktopId = d.Id });
                    if (p.IsForeground) entry.ForegroundProcessId = p.Id;
                }
                if (entry.ForegroundProcessId is null && entry.Processes.Count > 0)
                    entry.ForegroundProcessId = entry.Processes[0].Id;
                rebuilt.Add(entry);
            }

            _desktops.Clear();
            _desktops.AddRange(rebuilt);

            _activeDesktopId = activeDesktopId is not null && _desktops.Any(d => d.Id == activeDesktopId)
                ? activeDesktopId
                : _desktops.FirstOrDefault()?.Id;

            PersistLocked();
            RaiseLocked();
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
            _store.ClearAllDesktops();
        }
    }

    // -- Internals ------------------------------------------------------------

    private void Load()
    {
        lock (_lock)
        {
            _desktops.Clear();
            foreach (var d in _store.GetAllDesktops())
            {
                var entry = new DesktopEntry
                {
                    Id = d.Id,
                    Name = d.Name,
                    CreatedAt = d.CreatedAt,
                };
                foreach (var p in _store.GetProcessesForDesktop(d.Id))
                {
                    entry.Processes.Add(p);
                    if (p.IsForeground) entry.ForegroundProcessId = p.Id;
                }
                if (entry.ForegroundProcessId is null && entry.Processes.Count > 0)
                    entry.ForegroundProcessId = entry.Processes[0].Id;
                entry.Layout = LayoutJson.Deserialize(_store.GetDesktopLayoutJson(d.Id));
                foreach (var pty in _store.GetDesktopPtySessions(d.Id))
                    entry.PtySessions[pty.SessionId] = pty;
                _desktops.Add(entry);

                if (d.IsActive) _activeDesktopId = d.Id;
            }

            if (_activeDesktopId is null && _desktops.Count > 0)
                _activeDesktopId = _desktops[0].Id;
        }
    }

    private void EnsureAtLeastOneDesktop()
    {
        if (_desktops.Count > 0)
        {
            if (_activeDesktopId is null || _desktops.All(d => d.Id != _activeDesktopId))
                _activeDesktopId = _desktops[0].Id;
            return;
        }

        var id = Guid.NewGuid().ToString("N");
        _desktops.Add(new DesktopEntry
        {
            Id = id,
            Name = "Desktop 1",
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
            for (var j = 0; j < d.Processes.Count; j++)
            {
                var p = d.Processes[j];
                procs.Add(new ProcessSnapshot(
                    p.Id, p.Name, p.Type, p.Command, p.ConnectionProfileId,
                    p.SourceKind, p.SourceUri, p.Cwd, p.State,
                    p.Id == d.ForegroundProcessId, j));
            }
            // Split by kind here rather than in the renderer: the two lists are restored down
            // different paths, and PtySessions must keep meaning "inline PTY" — an agent row
            // leaking into it would be looked up in the process id-space, not found, and quietly
            // forgotten, which is the failure this whole linkage exists to prevent.
            var attachments = d.PtySessions.Values.OrderBy(a => a.CreatedAt).ToList();
            var ptys = attachments
                .Where(a => a.Kind is null or "" or "pty")
                .Select(a => new PtyAttachmentSnapshot(
                    a.SessionId, a.OwnerProcessId, a.Command, a.SourceKind, a.SourceUri,
                    a.DaemonInstanceId))
                .ToList();
            var agents = attachments
                .Where(a => a.Kind is not (null or "" or "pty"))
                .Select(a => new AgentAttachmentSnapshot(
                    a.SessionId, a.Kind, a.OwnerProcessId, a.Command, a.SourceKind, a.SourceUri,
                    a.DaemonInstanceId))
                .ToList();
            desktops.Add(new DesktopSnapshot(
                d.Id, d.Name, i, d.Id == _activeDesktopId,
                d.ForegroundProcessId, d.CreatedAt, procs,
                EnsureLayout(d), ptys, agents));
        }
        return new LayoutSnapshot(desktops, _activeDesktopId);
    }

    private void RaiseLocked() => LayoutChanged?.Invoke(this, SnapshotLocked());

    /// <summary>
    /// Mirrors the in-memory model to SessionStore. Full rewrite is acceptable:
    /// layouts are tiny (handful of desktops/processes) and mutations are
    /// human-paced, so simplicity beats incremental diffing here.
    /// </summary>
    private void PersistLocked()
    {
        var keptDesktops = new HashSet<string>();
        for (var i = 0; i < _desktops.Count; i++)
        {
            var d = _desktops[i];
            keptDesktops.Add(d.Id);
            _store.UpsertDesktop(new Desktop
            {
                Id = d.Id,
                Name = d.Name,
                SortOrder = i,
                IsActive = d.Id == _activeDesktopId,
                CreatedAt = d.CreatedAt,
                UpdatedAt = DateTime.UtcNow,
            });
            _store.SetDesktopLayoutJson(d.Id, LayoutJson.Serialize(EnsureLayout(d)));

            var keptProcesses = new HashSet<string>();
            for (var j = 0; j < d.Processes.Count; j++)
            {
                var p = d.Processes[j];
                keptProcesses.Add(p.Id);
                _store.UpsertDesktopProcess(p with
                {
                    DesktopId = d.Id,
                    IsForeground = p.Id == d.ForegroundProcessId,
                    SortOrder = j,
                });
            }

            foreach (var existing in _store.GetProcessesForDesktop(d.Id))
                if (!keptProcesses.Contains(existing.Id))
                    _store.DeleteDesktopProcess(existing.Id);
        }

        foreach (var existing in _store.GetAllDesktops())
            if (!keptDesktops.Contains(existing.Id))
                _store.DeleteDesktop(existing.Id);
    }
}
