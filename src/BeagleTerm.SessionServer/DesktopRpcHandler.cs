using System.Collections.Concurrent;
using BeagleTerm.Layout;
using BeagleTerm.Store;
using BeagleTerm.Terminal;
using System.Text.Json;

namespace BeagleTerm.SessionServer;

/// <summary>
/// desktop.* — the desktops this daemon owns. A desktop is an arrangement (tabs, panes, which
/// process sits where) that belongs to the host its work runs on, so a second computer attaches by
/// connecting here rather than by importing a copy. The GUI keeps only what is its own: which
/// desktop is the active tab, window size, dock width.
///
/// <para>
/// This is the layout model the GUI has always had (<see cref="LayoutService"/>) hosted on a
/// daemon-owned database, not a second implementation of it. Three differences are deliberate:
/// <list type="bullet">
/// <item><description>There is no <c>setActive</c>: the active tab is per client.</description></item>
/// <item><description><c>connectionProfileId</c> is ignored on the way in. Profile ids are minted per
/// install and mean nothing to another computer; a panel names its host by <c>sourceUri</c>.</description></item>
/// <item><description><c>desktop.shutdown</c> ends the work the rows record on this host first
/// (<see cref="DesktopWorkStop"/>) and forgets the rows only when nothing it can see — or cannot
/// place — is left running. The CLI and MCP get the whole shutdown from it; the GUI adds only what
/// this daemon cannot reach (another host's work, its own PTYs).</description></item>
/// </list>
/// </para>
///
/// <para>
/// Bounds are checked before anything is stored. Errors are fixed text; an exception escaping a
/// handler is scrubbed by the dispatcher, never echoed.
/// </para>
/// </summary>
internal sealed partial class DesktopRpcHandler : RpcHandlerBase
{
    internal const int MaxDesktops = 256;
    internal const int MaxProcessesPerDesktop = 512;
    internal const int MaxAttachmentsPerDesktop = 1024;
    internal const int MaxIdChars = 128;
    internal const int MaxNameChars = 256;
    internal const int MaxFieldChars = 4096;
    internal const int MaxPayloadBytes = 4 * 1024 * 1024;

    /// <summary>
    /// The most attachment payload and command lines one desktop may hold in all. Each is capped (<see cref="MaxPayloadBytes"/>,
    /// <see cref="LaunchLimits"/>), but restore sends every desktop in one reply and each change sends its rows, so the total is
    /// bounded where it is recorded and refused there with a reason, rather than found at restore as a reply too
    /// large to read.
    /// </summary>
    internal const long DefaultMaxDesktopPayloadBytes = 16L * 1024 * 1024;

    /// <inheritdoc cref="DefaultMaxDesktopPayloadBytes"/>
    internal long MaxDesktopPayloadBytes { get; init; } = DefaultMaxDesktopPayloadBytes;

    private readonly LayoutService _layout;

    /// <summary>This daemon's layout, for the wiring that mirrors tags onto its rows (SessionServer.WireEvents).</summary>
    internal LayoutService Layout => _layout;
    private readonly DesktopChangeFeed _feed = new();
    private readonly DesktopForwarding _forwarding;
    // Desktops made for a tmux window (CreateForWindow). In tmux a window ends with its last pane,
    // so one of these closes when a process leaving it leaves it empty. A desktop the user made is
    // never here and never closes on its own. In memory: after a daemon restart they are ordinary.
    private readonly ConcurrentDictionary<string, byte> _tmuxWindowDesktops = new();

    /// <summary>The live-update stream (tests read its revision).</summary>
    internal DesktopChangeFeed Feed => _feed;

    /// <summary>
    /// <c>window.*</c>: requests to the window's overlays and panels. It reaches windows through this
    /// feed's window subscriptions, so it lives beside it and ends with the same client cleanup.
    /// </summary>
    internal WindowCallRpcHandler Window { get; }

    public DesktopRpcHandler(LayoutService layout)
    {
        _layout = layout;
        _forwarding = new DesktopForwarding(_feed);
        Window = new WindowCallRpcHandler(_feed);
        Register("desktop.list", RpcWork.Plumbing, HandleList);
        Register("desktop.resolve", RpcWork.Plumbing, HandleResolve);
        Register("desktop.create", RpcWork.Plumbing, Mutate("create", HandleCreate));
        Register("desktop.detach", RpcWork.Plumbing, Mutate("detach", HandleDetach));
        Register("desktop.reattach", RpcWork.Plumbing, HandleReattach);
        Register("desktop.shutdown", RpcWork.Plumbing, HandleShutdown);
        Register("desktop.rename", RpcWork.Plumbing, Mutate("rename", HandleRename));
        Register("desktop.setHomeHost", RpcWork.Plumbing, Mutate("setHomeHost", HandleSetHomeHost));
        Register("desktop.reorder", RpcWork.Plumbing, Mutate("reorder", HandleReorder));
        Register("desktop.addProcess", RpcWork.Plumbing, Mutate("addProcess", HandleAddProcess));
        Register("desktop.removeProcess", RpcWork.Plumbing, Mutate("removeProcess", HandleRemoveProcess));
        Register("desktop.setForeground", RpcWork.Plumbing, Mutate("setForeground", HandleSetForeground));
        Register("desktop.updateProcess", RpcWork.Plumbing, Mutate("updateProcess", HandleUpdateProcess));
        Register("desktop.recordAttachment", RpcWork.Plumbing, Mutate("recordAttachment", HandleRecordAttachment));
        Register("desktop.forgetAttachment", RpcWork.Plumbing, Mutate("forgetAttachment", HandleForgetAttachment));
        // The pane tab groups (model pane-tabs): a change, applied here, never a window's whole copy.
        Register("desktop.changePaneTabs", RpcWork.Plumbing, Mutate("paneTabs", HandleChangePaneTabs));
        Register("desktop.moveProcess", RpcWork.Plumbing, Mutate("moveProcess", HandleMoveProcess));
        Register("desktop.setPlacement", RpcWork.Plumbing, Mutate("setPlacement", HandleSetPlacement));
        Register("desktop.setDockColumns", RpcWork.Plumbing, Mutate("setDockColumns", HandleSetDockColumns));
        // The CLI (docs/features/cli.md): its machines, target and shell, the accepted-command order and the move
        // trail. One table of ops shared with the GUI's own layout (ConsoleOps); each is desktop.{op}.
        foreach (var op in ConsoleOps.All)
            Register("desktop." + op, RpcWork.Plumbing, ConsoleMutate(op));
        RegisterLayouts(); // desktop layouts as files (DesktopRpcHandler.Layouts.cs)
        // Live updates, window requests and cross-host forwarding (DesktopRpcHandler.Live.cs).
        Register("desktop.subscribe", RpcWork.Plumbing, HandleSubscribe);
        Register("desktop.focus", RpcWork.Plumbing, HandleFocus);
        Register("desktop.split", RpcWork.Plumbing, HandleSplit);
        Register("desktop.directory", RpcWork.Plumbing, HandleDirectory);
        Register("desktop.forward", RpcWork.Plumbing, HandleForward);
        Register("desktop.forwardResult", RpcWork.Plumbing, HandleForwardResult);
    }

    /// <summary>A disconnecting client's subscription, and any forward or window call it was asked to perform, end with it.</summary>
    public void CleanupClient(string clientId)
    {
        _feed.Unsubscribe(clientId);
        _forwarding.ForgetWindow(clientId);
        Window.CleanupClient(clientId);
    }

    // -- Plumbing -------------------------------------------------------------

    /// <param name="reason">A fixed word for the window, which says it in its own words (LayoutHandler.WhyNotSaved).</param>
    /// <param name="field">What was too long, by its name on the wire.</param>
    private sealed class Invalid(string message, string? reason = null, string? field = null) : Exception(message)
    {
        public object? Details { get; } = reason is null ? null : new { reason, field };
    }

    private static Invalid TooLong(string field) => new($"'{field}' is too long", "too-long", field);

    /// <summary>
    /// What a write changed, for <c>desktop.changed</c>: the desktops whose RESULTING rows are sent,
    /// the ids removed, and op-specific fields. A null change announces nothing.
    /// </summary>
    private sealed record Change(IReadOnlyList<string> DesktopIds, IReadOnlyList<string>? Removed = null,
        IReadOnlyDictionary<string, object?>? Extra = null);

    /// <param name="Vacated">Desktops a process left in this write (remove, move, re-add elsewhere).</param>
    private sealed record Outcome(object Result, Change? Change, IReadOnlyList<string>? Vacated = null);

    private static Outcome Done(Change? change, object? result = null) => new(result ?? Ok, change);

    private static Change ForDesktop(string? desktopId, IReadOnlyDictionary<string, object?>? extra = null) =>
        new(desktopId is null ? [] : [desktopId], null, extra);

    private Func<ServerClient, JsonRpcRequest, CancellationToken, Task> Mutate(string op, Func<JsonRpcRequest, Outcome> body) =>
        async (client, request, ct) =>
        {
            Outcome outcome;
            try
            {
                outcome = body(request);
            }
            catch (Invalid bad)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, bad.Message, bad.Details, ct);
                return;
            }
            // Announced before the reply is written, on this chain: the revision order is the write order.
            long? rev = outcome.Change is { } change ? Publish(op, client.Id, OriginRequestId(request), change) : null;
            foreach (var vacated in outcome.Vacated ?? [])
                CloseIfEmptiedTmuxWindow(vacated);
            if (!request.IsNotification) await client.WriteResponseAsync(request.Id, WithRev(outcome.Result, rev), ct);
        };

    /// <summary>
    /// A CLI op on this client's <c>desktop:layout</c> chain, so two windows' accepts get one order. A refusal is
    /// InvalidParams with fixed text and a <c>reason</c> word; an op that changed the console's rows is announced
    /// as <c>desktop.changed</c> (the rows carry the machines and target), and a queue or trail change as one naming
    /// the console, so a second window re-reads it.
    /// </summary>
    private Func<ServerClient, JsonRpcRequest, CancellationToken, Task> ConsoleMutate(string op) =>
        async (client, request, ct) =>
        {
            ConsoleOpResult result;
            try
            {
                result = ConsoleOps.Invoke(_layout, op, request.Params ?? default);
            }
            catch (ConsoleOpException refused)
            {
                if (!request.IsNotification)
                    await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, refused.Message, new { reason = refused.Reason }, ct);
                return;
            }
            long? rev = null;
            if (result.DesktopId is { } desktopId)
            {
                var consoleId = request.GetStringParam("consoleId");
                rev = Publish(result.ChangedRows ? op : "console", client.Id, OriginRequestId(request),
                    ForDesktop(desktopId, new Dictionary<string, object?> { ["consoleId"] = consoleId, ["consoleOp"] = op }));
            }
            if (!request.IsNotification) await client.WriteResponseAsync(request.Id, new { result = result.Result, rev }, ct);
        };

    /// <summary>The origin a daemon-made close is announced under: no window's own echo.</summary>
    internal const string TmuxWindowClosedOrigin = "daemon:tmux-window";

    /// <summary>
    /// Closes a desktop made for a tmux window once nothing is left on it — no process and no
    /// attachment — announced as a <c>shutdown</c> so every window drops the tab. It used to stay
    /// as an empty tab after <c>kill-pane</c> or <c>join-pane</c> took its last pane. Kept when it is
    /// the last attached desktop (closing it would mint a replacement no window asked for).
    /// </summary>
    private void CloseIfEmptiedTmuxWindow(string desktopId)
    {
        if (!_tmuxWindowDesktops.ContainsKey(desktopId)) return;
        try
        {
            var desktops = _layout.ListDesktops().Desktops;
            if (desktops.FirstOrDefault(d => d.Id == desktopId) is not { } desktop) { _tmuxWindowDesktops.TryRemove(desktopId, out _); return; }
            if (desktop.Processes.Count > 0 || desktop.Attachments.Count > 0) return;
            if (!desktops.Any(d => d.Id != desktopId && d.DetachedAt is null)) return;
            _layout.ShutdownDesktop(desktopId, desktop);
            _tmuxWindowDesktops.TryRemove(desktopId, out _);
            ServerLog.Log($"desktop {desktopId}: its tmux window has no panes left; closed");
            Publish("shutdown", TmuxWindowClosedOrigin, null,
                new Change([], [desktopId], new Dictionary<string, object?> { ["desktopId"] = desktopId }));
        }
        catch (InvalidOperationException)
        {
            // Gained work between the read and the close: it stays.
        }
        catch (Exception ex)
        {
            ServerLog.Log($"closing an emptied tmux desktop failed: {ex.GetType().Name}");
        }
    }

    /// <summary>Test seam: whether a desktop is remembered as a tmux window's.</summary>
    internal bool IsTmuxWindowDesktop(string desktopId) => _tmuxWindowDesktops.ContainsKey(desktopId);

    /// <summary>
    /// The caller's own request id (the GUI passes the frontend's correlation id), echoed as
    /// <c>origin.requestId</c> so the window that made an edit recognises its own echo. Opaque; bounded.
    /// </summary>
    private static string? OriginRequestId(JsonRpcRequest r)
    {
        var v = r.GetStringParam("originRequestId");
        return v is { Length: > 0 and <= MaxIdChars } && !v.Any(char.IsControl) ? v : null;
    }

    /// <summary>Called between a write and its announcement (tests).</summary>
    internal Action<string>? AnnouncingForTest { get; set; }

    private long Publish(string op, string originClientId, string? originRequestId, Change change)
    {
        AnnouncingForTest?.Invoke(op);
        return _feed.Publish(op, originClientId, originRequestId, () => FieldsOf(change));
    }

    private Dictionary<string, object?> FieldsOf(Change change)
    {
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
        var rows = new List<DesktopSnapshot>(change.DesktopIds.Count);
        try
        {
            var all = _layout.ListDesktops().Desktops;
            foreach (var id in change.DesktopIds.Distinct())
                if (all.FirstOrDefault(d => d.Id == id) is { } row) rows.Add(WireRow(row));
        }
        catch (Exception ex)
        {
            // The write is committed; a row that cannot be read back is announced without it, and a
            // client missing the row it expected lists again rather than guess.
            ServerLog.Log($"desktop.changed row read failed: {ex.GetType().Name}");
        }
        fields["desktopId"] = change.DesktopIds.Count > 0 ? change.DesktopIds[0] : null;
        fields["desktops"] = rows;
        if (change.Removed is { Count: > 0 } removed) fields["removed"] = removed;
        if (change.Extra is { } extra) foreach (var (k, v) in extra) fields[k] = v;
        return fields;
    }

    /// <summary>
    /// A desktop as <c>desktop.changed</c> carries it: the whole row except its attachments, whose
    /// payloads (an editor's unsaved draft) can run to megabytes and change on their own cadence. An
    /// attachment op names the attachment instead; a client that needs them lists.
    /// </summary>
    private static DesktopSnapshot WireRow(DesktopSnapshot d) => d with { IsActive = false, Attachments = null };

    private static object WithRev(object result, long? rev) =>
        rev is null || !ReferenceEquals(result, Ok) ? result : new { ok = true, rev };

    private static readonly object Ok = new { ok = true };

    private static string? Text(JsonRpcRequest r, string name, int max)
    {
        var v = r.GetStringParam(name);
        if (v is null) return null;
        if (v.Length > max) throw TooLong(name);
        return v;
    }

    private static string Id(JsonRpcRequest r, string name)
    {
        var v = r.GetStringParam(name);
        if (string.IsNullOrWhiteSpace(v) || v.Length > MaxIdChars || v.Any(char.IsControl))
            throw new Invalid($"Invalid '{name}'");
        return v;
    }

    private static string? OptionalId(JsonRpcRequest r, string name) =>
        r.GetStringParam(name) is null ? null : Id(r, name);

    // -- Reads ----------------------------------------------------------------

    /// <summary>
    /// Which desktop each daemon process sits on, as this daemon's own store records it: a desktop
    /// process by its <c>DaemonProcessId</c>, an inline terminal or chat by its attachment id (a
    /// <c>process.*</c> id). For <c>msg.directory</c>; a store that cannot be read answers empty,
    /// because "on which desktop" is a label there, never a reason to fail the listing.
    /// </summary>
    /// <summary>
    /// Every daemon process id this daemon's desktops record, detached desktops included — what
    /// <c>process.unplaced</c> subtracts. Null when the store could not be read: an unreadable record
    /// is not an empty one.
    /// </summary>
    private (long Rev, IReadOnlyDictionary<string, string> Names)? _userNames;

    /// <summary>
    /// The names the user gave this daemon's processes on its own desktops (a row renamed with
    /// <c>nameSource: "user"</c>), by daemon process id — one of the facts <see cref="TerminalNaming"/> reads, so a
    /// rename made in the window names the terminal on every surface, and survives a restart with its row. Cached per
    /// change-feed revision (every write publishes one); a store that cannot be read names nothing.
    /// </summary>
    internal IReadOnlyDictionary<string, string> UserNamedDaemonProcesses()
    {
        var rev = _feed.Rev;
        if (_userNames is { } cached && cached.Rev == rev) return cached.Names;
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var d in _layout.ListDesktops().Desktops)
                foreach (var p in d.Processes)
                    if (p.NameSource == ProcessNameSources.User && p.DaemonProcessId is { Length: > 0 } pid && !string.IsNullOrWhiteSpace(p.Name))
                        names[pid] = p.Name;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"desktop lookup for terminal names failed: {ex.GetType().Name}");
            return names;
        }
        _userNames = (rev, names);
        return names;
    }

    /// <summary>The origin a rename made through <c>process.rename</c> is announced under.</summary>
    internal const string ProcessRenameOrigin = "daemon:process.rename";

    /// <summary>
    /// <c>process.rename</c>'s half on the layout: every row that shows <paramref name="daemonProcessId"/> takes the
    /// name as the user's (or, cleared, goes back to an automatic one), announced to every window like any edit.
    /// </summary>
    internal void NameRowsOf(string daemonProcessId, string? name)
    {
        try
        {
            foreach (var d in _layout.ListDesktops().Desktops)
                foreach (var p in d.Processes.Where(p => p.DaemonProcessId == daemonProcessId))
                {
                    if (name is null) _layout.UpdateProcess(p.Id, nameSource: ProcessNameSources.Auto);
                    else _layout.UpdateProcess(p.Id, name: name, nameSource: ProcessNameSources.User);
                    Publish("updateProcess", ProcessRenameOrigin, null, ForDesktop(d.Id, ProcessField(p.Id)));
                }
        }
        catch (Exception ex)
        {
            ServerLog.Log($"renaming a terminal's desktop rows failed: {ex.GetType().Name}");
        }
    }

    internal IReadOnlySet<string>? RecordedDaemonProcesses()
    {
        try
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var d in _layout.ListDesktops().Desktops)
                ids.UnionWith(DesktopStopNames.Named(d));
            return ids;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"desktop lookup for process.unplaced failed: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>The process a terminal tile's row names (<see cref="TileStarts"/>); null when it has none, or no row here.</summary>
    internal (string ProcessId, string? Instance)? DaemonProcessOfTile(string tileId)
    {
        try
        {
            return _layout.ListDesktops().Desktops.SelectMany(d => d.Processes)
                .FirstOrDefault(p => p.Id == tileId && p.Type == "pty") is { DaemonProcessId: { Length: > 0 } id } row ? (id, row.DaemonInstanceId) : null;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"desktop lookup for a tile's start failed: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>Whether a desktop here has the process <paramref name="id"/>, a console's say; true when the rows cannot be read.</summary>
    internal bool HasProcess(string id)
    {
        try { return _layout.ListDesktops().Desktops.Any(d => d.Processes.Any(p => p.Id == id)); }
        catch (Exception ex)
        {
            ServerLog.Log($"desktop lookup for a console failed: {ex.GetType().Name}");
            return true;
        }
    }

    /// <summary>The terminal tile, on any desktop, whose row names <paramref name="processId"/>; null when none does, or the rows cannot be read.</summary>
    internal string? TileOfDaemonProcess(string processId)
    {
        try
        {
            return _layout.ListDesktops().Desktops.SelectMany(d => d.Processes).FirstOrDefault(p => p.Type == "pty" && p.DaemonProcessId == processId)?.Id;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"desktop lookup for a process's tile failed: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>
    /// Whether a desktop other than <paramref name="desktopId"/> records <paramref name="processId"/>, as a tile's or an inline
    /// terminal. Rows that cannot be read count as yes: what may be another desktop's is not ended.
    /// </summary>
    internal bool IsOnAnotherDesktop(string processId, string desktopId)
    {
        try { return _layout.ListDesktops().Desktops.Any(d => d.Id != desktopId && DesktopStopNames.Named(d).Contains(processId)); }
        catch (Exception ex)
        {
            ServerLog.Log($"desktop lookup for a process failed: {ex.GetType().Name}");
            return true;
        }
    }

    internal IReadOnlyDictionary<string, (string Id, string Name)> DesktopsByDaemonProcess()
    {
        var map = new Dictionary<string, (string Id, string Name)>(StringComparer.Ordinal);
        try
        {
            foreach (var d in _layout.ListDesktops().Desktops)
            {
                foreach (var p in d.Processes)
                    if (p.DaemonProcessId is { Length: > 0 } pid) map[pid] = (d.Id, d.Name);
                // A tab whose shell is a session manager (a PowerShell tab) has no daemon process: its own id is what
                // its manager is keyed by, and what a spawn typed in it names as its origin (ProcessRpcHandler.Fleet).
                foreach (var p in d.Processes)
                    if (p.Id is { Length: > 0 } tab) map.TryAdd(tab, (d.Id, d.Name));
                foreach (var a in d.Attachments ?? [])
                    if (a.Kind is "pty" or "claude") map.TryAdd(a.Id, (d.Id, d.Name));
            }
        }
        catch (Exception ex)
        {
            ServerLog.Log($"desktop lookup for msg.directory failed: {ex.GetType().Name}");
        }
        return map;
    }

    /// <summary>
    /// A desktop for a tmux window (<c>new-window</c>, <c>break-pane</c>; ProcessRpcHandler.Panes):
    /// its id, or null at the desktop limit or when the store fails. The GUI opens it as a tab when
    /// told (<c>process.windowOpened</c>).
    /// </summary>
    internal string? CreateForWindow(string name)
    {
        try
        {
            if (_layout.ListDesktops().Desktops.Count >= MaxDesktops) return null;
            var clean = new string(name.Where(c => !char.IsControl(c)).Take(MaxNameChars).ToArray()).Trim();
            var id = _layout.CreateDesktop(clean.Length > 0 ? clean : "window", Guid.NewGuid().ToString());
            if (id is not null) _tmuxWindowDesktops[id] = 0;
            return id;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"desktop for a tmux window failed: {ex.GetType().Name}");
            return null;
        }
    }

    private Task HandleList(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return Task.CompletedTask;
        var layout = _layout.ListDesktops();
        // ActiveDesktopId / IsActive are this daemon's single-process notion; the active tab is per
        // client, so neither is sent.
        var desktops = layout.Desktops.Select(d => d with { IsActive = false }).ToArray();
        // `rev` is read before the list: a write landing between the two is announced with a later
        // revision and applied on top, so a client starts in sync, never ahead.
        var rev = _feed.Rev;
        return client.WriteResponseAsync(request.Id,
            new
            {
                daemonInstanceId = SessionServer.InstanceId,
                rev,
                desktops,
                // Desktops other hosts own, as a window last told this daemon (desktop.directory):
                // what `bctl desktop list --all-hosts` shows, and whom to name when an edit
                // cannot be forwarded. Empty when no window ever said. Never one of this daemon's
                // own: a window that reaches this host under two names (a default distro and its
                // name, an IP and a host name) reports its desktops back to it as another host's.
                elsewhere = _forwarding.Directory.Where(e => desktops.All(d => d.Id != e.Id)).ToList(),
            }, ct);
    }

    private async Task HandleReattach(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        string id;
        try { id = Id(request, "id"); }
        catch (Invalid bad)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, bad.Message, ct);
            return;
        }
        if (request.IsNotification) return;
        var reattached = _layout.ReattachDesktop(id);
        if (reattached) Publish("reattach", client.Id, OriginRequestId(request), ForDesktop(id));
        // Both false cases are told apart: the GUI answers "already a tab" and "unknown" differently.
        await client.WriteResponseAsync(request.Id, new
        {
            reattached,
            known = reattached || _layout.IsKnownDesktop(id),
            desktop = reattached ? _layout.ListDesktops().Desktops.FirstOrDefault(d => d.Id == id) : null,
        }, ct);
    }

    // -- Desktop mutations ----------------------------------------------------

    private Outcome HandleCreate(JsonRpcRequest r)
    {
        var id = OptionalId(r, "id");
        var name = Text(r, "name", MaxNameChars);
        var existing = _layout.ListDesktops().Desktops;
        if (existing.Count >= MaxDesktops && (id is null || existing.All(d => d.Id != id)))
            throw new Invalid("Desktop limit reached", "too-many-desktops");
        var made = _layout.CreateDesktop(name, id);
        return Done(ForDesktop(made), new { id = made });
    }

    /// <summary>Raised when the user closes a desktop, with the daemon processes it showed: they run on, but nobody sees them.</summary>
    internal Action<IReadOnlyList<string>>? DesktopClosed { get; set; }

    private Outcome HandleDetach(JsonRpcRequest r)
    {
        // What was live and blocked in it as it closed. Checked before anything is stored, like
        // every other field: kinds are short identifiers, counts are bounded.
        var summary = DesktopCloseSummary.Parse(r.GetParam("closeSummary"), out var summaryError);
        if (summaryError is not null) throw new Invalid(summaryError);
        var id = Id(r, "id");
        var replacementId = OptionalId(r, "replacementId");
        string[] shown = [.. DesktopsByDaemonProcess().Where(p => p.Value.Id == id).Select(p => p.Key)];
        _layout.DetachDesktop(id, replacementId, Text(r, "replacementName", MaxNameChars), summary);
        DesktopClosed?.Invoke(shown);
        return Done(new Change(replacementId is null ? [id] : [id, replacementId]));
    }

    /// <summary>Most ids a caller may say it stopped on other hosts; the rest are ignored (kept, the safe side).</summary>
    internal const int MaxStoppedElsewhere = MaxProcessesPerDesktop + MaxAttachmentsPerDesktop;

    /// <summary>Fixed public text for a shutdown that kept the desktop because work is still running.</summary>
    internal const string ShutdownIncompleteMessage = "Could not stop all desktop work; the desktop was kept";

    /// <summary>Fixed public text for a desktop that gained work after the caller read it.</summary>
    internal const string ShutdownChangedMessage = "The desktop gained work since it was read; it was kept";

    /// <summary>Desktops whose shutdown is running, so a second one (another client's) is refused, not interleaved.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _shuttingDown = new(StringComparer.Ordinal);

    /// <summary>
    /// <c>desktop.shutdown { id, expected?, stopped?, abandoned?, force? }</c> — ends the desktop's recorded work
    /// on this host, then forgets its rows. The GUI, <c>bctl desktop shutdown</c> and the MCP
    /// tool all end here; none of them decides what is stopped.
    ///
    /// <para>
    /// <list type="bullet">
    /// <item><description>The work is ended by <see cref="WorkStop"/> (<see cref="DesktopWorkStop"/>):
    /// terminals, shells its tabs own, inline PTYs and agent chats, by the stop rule's naming. What
    /// the rule keeps for another desktop is reported as kept and does not hold the rows.</description></item>
    /// <item><description>Anything that could not be ended — a failure, a record on a host this daemon
    /// cannot verify — keeps the desktop, and the error's <c>data.failures</c> says what and why. Rows
    /// are never forgotten for work that may still be running unreachable.</description></item>
    /// <item><description><c>expected</c> is the desktop as the caller last saw it (what the user agreed
    /// to end). If the desktop has gained a process or a session since, the shutdown is REFUSED before
    /// anything stops (<c>reason: changed</c>): ending work nobody saw is the unsafe choice, and a
    /// refusal costs a retry. Work added while this host is stopping is caught again at the forget.</description></item>
    /// <item><description><c>stopped</c> lists records the caller ended on other hosts (the GUI reaches
    /// every host through its bridges). A fact, not a verdict: anything live here is ended here
    /// regardless.</description></item>
    /// <item><description><c>abandoned</c> lists records the user confirmed leaving behind because their host
    /// cannot be reached. Everything else is ended as usual and any other failure still keeps the
    /// desktop; only those records may be forgotten unended.</description></item>
    /// <item><description><c>force: true</c> forgets the rows without stopping anything: the user
    /// confirmed abandoning work that could not be verified (a decommissioned host).</description></item>
    /// </list>
    /// </para>
    ///
    /// <para>
    /// It runs on the client's <c>desktop:layout</c> chain like every other desktop write, so the
    /// revision it announces is in that client's write order; the stops are fast when the GUI has
    /// already ended its part, and bounded by the stops' own deadlines otherwise.
    /// </para>
    /// </summary>
    private async Task HandleShutdown(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        string id;
        DesktopSnapshot? expected;
        HashSet<string> stoppedElsewhere, onOwnerHost, abandoned;
        try
        {
            id = Id(request, "id");
            expected = ParseExpected(request);
            stoppedElsewhere = ParseIds(request, "stopped");
            onOwnerHost = ParseIds(request, "onOwnerHost");
            abandoned = ParseIds(request, "abandoned");
        }
        catch (Invalid bad)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, bad.Message, ct);
            return;
        }
        var force = request.GetParam("force") is { ValueKind: JsonValueKind.True };

        if (!_shuttingDown.TryAdd(id, 0))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Desktop shutdown is already in progress", new { reason = "in-progress" }, ct);
            return;
        }
        var askWindow = false;
        DesktopStopVerdict? verdict = null;
        try
        {
            var desktop = _layout.ListDesktops().Desktops.FirstOrDefault(d => d.Id == id);
            if (desktop is not null && !force)
            {
                if (expected is not null && DesktopStopNames.GainedWork(desktop, expected))
                {
                    await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, ShutdownChangedMessage,
                        new { reason = "changed", kept = true }, ct);
                    return;
                }
                if (HasWork(desktop))
                {
                    if (WorkStop is null)
                    {
                        // A daemon built without the stopper cannot end work; forgetting the rows
                        // anyway is exactly the orphaning this handler exists to prevent.
                        await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, ShutdownIncompleteMessage,
                            new { reason = "work-running", kept = true }, ct);
                        return;
                    }
                    verdict = await WorkStop.StopAsync(desktop, stoppedElsewhere, ct, onOwnerHost, abandoned);
                    // What this host cannot reach, an open window can. Not for a window's own request (it
                    // sends what it ended, and would be asked to ask itself), nor over a stop that failed here.
                    askWindow = verdict.Failures.Any(f => f.Elsewhere) && verdict.Failures.All(f => f.Elsewhere)
                        && !client.IsWindow
                        && expected is null && request.GetParam("stopped") is null && _feed.HasWindow;
                    if (!verdict.Complete && !askWindow)
                    {
                        await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, ShutdownIncompleteMessage,
                            new
                            {
                                reason = "work-running", kept = true,
                                failures = verdict.Failures.Select(f => new { id = f.Id, kind = f.Kind, reason = f.Reason }),
                                stopped = verdict.Stopped,
                                keptForOtherDesktops = verdict.KeptForOtherDesktops,
                            }, ct);
                        return;
                    }
                }
            }

            if (!askWindow)
            {
                // Asked last: a terminal that was started again after its own stop, while another was still being stopped, runs.
                if (verdict is not null && WorkStop!.StillRuns(desktop!, abandoned))
                {
                    await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, ShutdownChangedMessage,
                        new { reason = "changed", kept = true, stopped = verdict.Stopped }, ct);
                    return;
                }
                try
                {
                    // Guarded by what was stopped: work recorded while the stop ran is not forgotten.
                    _layout.ShutdownDesktop(id, force ? null : desktop);
                }
                catch (InvalidOperationException)
                {
                    await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, ShutdownChangedMessage,
                        new { reason = "changed", kept = true, stopped = verdict?.Stopped ?? [] }, ct);
                    return;
                }
                var rev = Publish("shutdown", client.Id, OriginRequestId(request),
                    new Change([], [id], new Dictionary<string, object?> { ["desktopId"] = id }));
                if (request.IsNotification) return;
                await client.WriteResponseAsync(request.Id, new
                {
                    ok = true,
                    rev,
                    // The verdict, for the CLI and MCP to show as it is: ended, kept because another
                    // desktop still uses it, and ended by the caller on another host.
                    stopped = verdict?.Stopped ?? [],
                    keptForOtherDesktops = verdict?.KeptForOtherDesktops ?? [],
                    stoppedElsewhere = verdict?.StoppedElsewhere ?? [],
                    abandoned = verdict?.Abandoned ?? [],
                    forced = force,
                }, ct);
            }
        }
        finally
        {
            _shuttingDown.TryRemove(id, out _);
        }
        // After the guard is released: the window ends what it reaches and then asks for this same shutdown.
        if (askWindow) await ShutdownThroughWindowAsync(client, request, id, verdict!, ct);
    }

    /// <summary>The desktop's work-half collaborator; null in a daemon built without one, which then refuses to forget work.</summary>
    internal DesktopWorkStop? WorkStop { get; set; }

    private static bool HasWork(DesktopSnapshot d) =>
        d.Processes.Count > 0 || (d.Attachments ?? []).Any(a => DesktopAttachmentKinds.IsSession(a.Kind));

    private static readonly JsonSerializerOptions SnapshotJson = new(JsonSerializerDefaults.Web);

    private static DesktopSnapshot? ParseExpected(JsonRpcRequest r)
    {
        if (r.GetParam("expected") is not { ValueKind: not JsonValueKind.Null } el) return null;
        DesktopSnapshot? snapshot;
        try { snapshot = el.ValueKind == JsonValueKind.Object ? el.Deserialize<DesktopSnapshot>(SnapshotJson) : null; }
        catch (JsonException) { snapshot = null; }
        if (snapshot?.Processes is null || snapshot.Processes.Count > MaxProcessesPerDesktop
            || (snapshot.Attachments?.Count ?? 0) > MaxAttachmentsPerDesktop)
            throw new Invalid("Invalid 'expected'");
        return snapshot;
    }

    /// <summary>
    /// A bounded id list the caller sends with a shutdown: <c>stopped</c> (records it ended),
    /// <c>onOwnerHost</c> (records it routed to this daemon's own host and left to it) or
    /// <c>abandoned</c> (records the user confirmed leaving behind).
    /// </summary>
    private static HashSet<string> ParseIds(JsonRpcRequest r, string name)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (r.GetParam(name) is not { ValueKind: not JsonValueKind.Null } el) return ids;
        if (el.ValueKind != JsonValueKind.Array) throw new Invalid($"Invalid '{name}'");
        foreach (var item in el.EnumerateArray())
        {
            if (ids.Count >= MaxStoppedElsewhere) break;
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 and <= MaxIdChars } s)
                ids.Add(s);
        }
        return ids;
    }

    private Outcome HandleRename(JsonRpcRequest r)
    {
        var name = Text(r, "name", MaxNameChars);
        if (string.IsNullOrWhiteSpace(name)) throw new Invalid("Invalid 'name'");
        var id = Id(r, "id");
        _layout.RenameDesktop(id, name);
        return Done(ForDesktop(id));
    }

    /// <summary>
    /// The name the user gave this desktop while this host was away (<see cref="DeliveryKinds.DesktopName"/>): given if its name is still one
    /// they saw. Announced as any rename is.
    /// </summary>
    internal MessageRpcHandler.SettingResult RenameIf(string id, IReadOnlyList<string> seen, string name)
    {
        try
        {
            var (found, was, renamed) = _layout.RenameDesktopIf(id, seen, name);
            if (!found) return new(MessageRpcHandler.SettingState.NotFound);
            if (renamed) Publish("rename", GivenElsewhereOrigin, null, ForDesktop(id));
            return renamed || was == name ? new(MessageRpcHandler.SettingState.Applied) : new(MessageRpcHandler.SettingState.Changed, was);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"desktop {id} was not renamed as asked elsewhere: {ex.GetType().Name}");
            return new(MessageRpcHandler.SettingState.NotSaved);
        }
    }

    /// <summary>The origin of a change the user made while this host was away: no window's own echo.</summary>
    internal const string GivenElsewhereOrigin = "given-elsewhere";

    private Outcome HandleSetHomeHost(JsonRpcRequest r)
    {
        var key = Text(r, "homeHostKey", MaxHomeHostChars);
        if (!DesktopHomeHost.IsValidKey(key)) throw new Invalid("Invalid 'homeHostKey'");
        var id = Id(r, "id");
        if (!_layout.SetHomeHost(id, key!)) throw new Invalid("Unknown desktop");
        return Done(ForDesktop(id));
    }

    private const int MaxHomeHostChars = 512;

    private Outcome HandleReorder(JsonRpcRequest r)
    {
        if (GetIntParam(r, "fromIndex") is not int from || GetIntParam(r, "toIndex") is not int to
            || from < 0 || to < 0 || from >= MaxDesktops || to >= MaxDesktops)
            throw new Invalid("Invalid index");
        _layout.ReorderDesktop(from, to);
        // The resulting order of every desktop, not the indices: an index means nothing to a client
        // whose tab list is not exactly this daemon's.
        var order = _layout.ListDesktops().Desktops.Select(d => d.Id).ToArray();
        return Done(new Change([], null, new Dictionary<string, object?> { ["order"] = order }));
    }

    // -- Process mutations ----------------------------------------------------

    private Outcome HandleAddProcess(JsonRpcRequest r)
    {
        var desktopId = Id(r, "desktopId");
        if (r.GetParam("process") is not { ValueKind: JsonValueKind.Object } el) throw new Invalid("Missing 'process'");

        var desktop = _layout.ListDesktops().Desktops.FirstOrDefault(d => d.Id == desktopId);
        if (desktop is not null && desktop.Processes.Count >= MaxProcessesPerDesktop
            && desktop.Processes.All(p => p.Id != JsonString(el, "id")))
            throw new Invalid("Process limit reached", "desktop-full");

        var processId = BoundedId(el, "id");
        var (command, args) = (JsonString(el, "command", LaunchLimits.MaxCommandLineChars), JsonArgs(el));
        // A re-add from another desktop moves the process: both desktops' rows change.
        var owner = _layout.ListDesktops().Desktops.FirstOrDefault(d => d.Processes.Any(p => p.Id == processId));
        var from = owner?.Id;
        var prior = owner?.Processes.First(p => p.Id == processId);
        // What will be stored: a re-add without arguments keeps the row's own (LayoutService.AddProcess).
        if (!LaunchLimits.Fits(command, args ?? prior?.Args)) throw TooLong("args");
        var waiting = JsonArgs(el, "waiting");
        if (waiting is { Count: > 0 } && !LaunchLimits.Fits(waiting[0], waiting.Skip(1).ToArray())) throw TooLong("waiting");
        RefuseOverTotal(desktop, LineChars(command, args ?? prior?.Args) + LineChars(null, waiting),
            from == desktopId ? LineChars(prior?.Command, prior?.Args) + LineChars(null, prior?.Waiting) : 0, "the command line");
        var added = new DesktopProcess
        {
            Id = processId,
            DesktopId = desktopId,
            Name = JsonString(el, "name", MaxNameChars) ?? "",
            Type = JsonString(el, "type", 64) ?? "powershell",
            Command = command,
            // Never stored: a profile id is minted per install and means nothing on another computer.
            ConnectionProfileId = null,
            SourceKind = JsonString(el, "sourceKind", 64),
            SourceUri = JsonString(el, "sourceUri", MaxFieldChars),
            Cwd = JsonString(el, "cwd", MaxFieldChars),
            State = JsonString(el, "state", 64) ?? "running",
            Pid = JsonInt(el, "pid"),
            IsForeground = el.TryGetProperty("isForeground", out var fg) && fg.ValueKind == JsonValueKind.True,
            SortOrder = JsonInt(el, "sortOrder") ?? 0,
            DaemonProcessId = JsonString(el, "daemonProcessId", MaxFieldChars),
            DaemonInstanceId = JsonString(el, "daemonInstanceId", MaxFieldChars),
            SessionKey = JsonString(el, "sessionKey", MaxFieldChars),
            Args = args,
            Waiting = waiting is { Count: > 0 } ? waiting : null,
            NameSource = ProcessNameSources.Normalize(JsonString(el, "nameSource", 16)),
            Place = ProcessPlaces.Normalize(JsonString(el, "place", ProcessPlaces.MaxChars)),
        };
        try { _layout.AddProcess(desktopId, added); }
        catch (ConsoleOpException refused) { throw new Invalid(refused.Message, refused.Reason); }
        return new Outcome(Ok, new Change(from is null || from == desktopId ? [desktopId] : [desktopId, from], null,
            ProcessField(processId)), from is null || from == desktopId ? null : [from]);
    }

    private Outcome HandleRemoveProcess(JsonRpcRequest r)
    {
        var processId = Id(r, "processId");
        var desktopId = DesktopOfProcess(processId);
        if (ClosedByUser(r) && DaemonProcessOfTile(processId) is { } tile) LostClosedByUser?.Invoke(tile.ProcessId, false);
        _layout.RemoveProcess(processId);
        return new Outcome(Ok, ForDesktop(desktopId, ProcessField(processId)), desktopId is null ? null : [desktopId]);
    }

    private Outcome HandleSetForeground(JsonRpcRequest r)
    {
        var desktopId = Id(r, "desktopId");
        var processId = Id(r, "processId");
        _layout.SetForeground(desktopId, processId);
        return Done(ForDesktop(desktopId, ProcessField(processId)));
    }

    private Outcome HandleUpdateProcess(JsonRpcRequest r)
    {
        var processId = Id(r, "processId");
        var command = Text(r, "command", LaunchLimits.MaxCommandLineChars);
        if (command is not null)
        {
            var desktop = _layout.ListDesktops().Desktops.FirstOrDefault(d => d.Processes.Any(p => p.Id == processId));
            var prior = desktop?.Processes.First(p => p.Id == processId);
            if (!LaunchLimits.Fits(command, prior?.Args)) throw TooLong("command");
            RefuseOverTotal(desktop, LineChars(command, prior?.Args), LineChars(prior?.Command, prior?.Args), "the command line");
        }
        _layout.UpdateProcess(processId,
            state: Text(r, "state", 64),
            pid: GetIntParam(r, "pid"),
            cwd: Text(r, "cwd", MaxFieldChars),
            daemonProcessId: Text(r, "daemonProcessId", MaxFieldChars),
            daemonInstanceId: Text(r, "daemonInstanceId", MaxFieldChars),
            sessionKey: Text(r, "sessionKey", MaxFieldChars),
            name: Text(r, "name", MaxNameChars),
            command: command,
            nameSource: ProcessNameSources.Normalize(Text(r, "nameSource", 16)),
            place: ProcessPlaces.Normalize(Text(r, "place", ProcessPlaces.MaxChars)));
        return Done(ForDesktop(DesktopOfProcess(processId), ProcessField(processId)));
    }

    // -- Placement and moves --------------------------------------------------

    /// <summary>
    /// One transactional move. Answers <c>{ok, fromDesktopId}</c>; an unknown process or target is
    /// an error, not a silent no-op, because the CLI reports it.
    /// </summary>
    private Outcome HandleMoveProcess(JsonRpcRequest r)
    {
        var processId = Id(r, "processId");
        var toDesktopId = Id(r, "toDesktopId");
        var desktops = _layout.ListDesktops().Desktops;
        var target = desktops.FirstOrDefault(d => d.Id == toDesktopId) ?? throw new Invalid("Unknown desktop");
        if (desktops.All(d => d.Processes.All(p => p.Id != processId))) throw new Invalid("Unknown process");
        if (target.Processes.Count >= MaxProcessesPerDesktop && target.Processes.All(p => p.Id != processId))
            throw new Invalid("Process limit reached", "desktop-full");
        string from;
        try { from = _layout.MoveProcess(processId, toDesktopId) ?? throw new Invalid("Unknown process"); }
        catch (ConsoleOpException refused) { throw new Invalid(refused.Message, refused.Reason); }
        return new Outcome(new { ok = true, fromDesktopId = from },
            new Change(from == toDesktopId ? [toDesktopId] : [toDesktopId, from], null,
                new Dictionary<string, object?> { ["processId"] = processId, ["fromDesktopId"] = from }),
            from == toDesktopId ? null : [from]);
    }

    /// <summary>
    /// Pane or drawer, a pinned size, and the dock column. <c>placement</c> is <c>pane</c> |
    /// <c>drawer</c> (omitted: unchanged); <c>size</c> is a percent, 1-100; <c>pinned</c> a bool;
    /// <c>column</c> one of the desktop's dock columns, by id, 1-based position or type
    /// (<see cref="DockColumns.Find"/>). An unknown process, or a column its desktop does not have,
    /// is an error.
    /// </summary>
    private Outcome HandleSetPlacement(JsonRpcRequest r)
    {
        var processId = Id(r, "processId");
        var kind = Text(r, "placement", 16);
        if (kind is not null && !ProcessPlacement.IsKnownKind(kind)) throw new Invalid("Invalid 'placement'");
        int? size = null;
        if (r.GetParam("size") is { ValueKind: not JsonValueKind.Null })
        {
            size = GetIntParam(r, "size");
            if (size is not (>= 1 and <= 100)) throw new Invalid("Invalid 'size'");
        }
        bool? pinned = r.GetParam("pinned") is { } p
            ? p.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null => null,
                _ => throw new Invalid("Invalid 'pinned'"),
            }
            : null;
        var column = Text(r, "column", DockColumns.MaxIdChars);
        if (column is not null)
        {
            // An id, a 1-based position or a type (DockColumns.Find): the stored value is always the id.
            var owner = DesktopOfProcess(processId) ?? throw new Invalid("Unknown process");
            column = DockColumns.Find(_layout.DockColumnsOf(owner), column)?.Id ?? throw new Invalid("Unknown column");
        }
        if (kind is null && size is null && pinned is null && column is null) throw new Invalid("Nothing to set");
        var desktopId = _layout.SetPlacement(processId, kind, size, pinned, column) ?? throw new Invalid("Unknown process");
        return Done(ForDesktop(desktopId, ProcessField(processId)));
    }

    /// <summary>
    /// <c>desktop.setDockColumns {desktopId, columns: [{id, type}]}</c>: the dock's columns, in
    /// order. Types are <c>preview</c> | <c>compact</c>; 1 to <see cref="DockColumns.MaxColumns"/>
    /// columns with unique ids. A process in a column that is no longer listed moves to the first.
    /// </summary>
    private Outcome HandleSetDockColumns(JsonRpcRequest r)
    {
        var desktopId = Id(r, "desktopId");
        if (r.GetParam("columns") is not { ValueKind: JsonValueKind.Array } arr) throw new Invalid("Invalid 'columns'");
        if (arr.GetArrayLength() > DockColumns.MaxColumns) throw new Invalid($"A dock holds at most {DockColumns.MaxColumns} columns");
        var columns = new List<DockColumn>();
        foreach (var c in arr.EnumerateArray())
        {
            if (c.ValueKind != JsonValueKind.Object
                || !c.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String
                || !c.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String)
                throw new Invalid("Invalid 'columns'");
            columns.Add(new DockColumn(id.GetString()!, type.GetString()!));
        }
        if (DockColumns.Validate(columns) is { } why) throw new Invalid(why);
        if (!_layout.SetDockColumns(desktopId, columns)) throw new Invalid("Unknown desktop");
        return Done(ForDesktop(desktopId));
    }

    private static Dictionary<string, object?> ProcessField(string? processId) => new() { ["processId"] = processId };

    private string? DesktopOfProcess(string processId) =>
        _layout.ListDesktops().Desktops.FirstOrDefault(d => d.Processes.Any(p => p.Id == processId))?.Id;

    // -- Attachment mutations -------------------------------------------------

    /// <summary>Told of every attachment once a desktop records it (<see cref="TileStarts.Recorded"/>).</summary>
    internal Action<string>? TerminalRecorded { get; set; }

    /// <summary><c>kind</c> is required and never inferred: a row whose kind was guessed restores through the wrong path.</summary>
    private Outcome HandleRecordAttachment(JsonRpcRequest r)
    {
        var desktopId = Id(r, "desktopId");
        var id = Id(r, "id");
        var kind = Text(r, "kind", 64);
        if (string.IsNullOrWhiteSpace(kind)) throw new Invalid("Missing 'kind'");

        string? payload = null;
        if (r.GetParam("payload") is { } p)
        {
            // Objects only, stored verbatim. A scalar or array signals the caller meant something else.
            if (p.ValueKind != JsonValueKind.Object) throw new Invalid("'payload' must be an object");
            payload = p.GetRawText();
            if (payload.Length > MaxPayloadBytes) throw new Invalid("'payload' is too large", "too-large");
            // An HTTP request panel's definition is stored with its typed credentials blanked.
            payload = BeagleTerm.Capabilities.HttpCredentials.ForPersistedPanelPayload(payload);
        }

        var desktop = _layout.ListDesktops().Desktops.FirstOrDefault(d => d.Id == desktopId);
        if (desktop?.Attachments is { } existing && existing.Count >= MaxAttachmentsPerDesktop
            && existing.All(a => a.Id != id))
            throw new Invalid("Attachment limit reached", "desktop-full");

        var command = Text(r, "command", LaunchLimits.MaxCommandLineChars);
        // A re-record replaces the attachment, and keeps its payload when it brings none (LayoutService.RecordAttachment).
        var prior = desktop?.Attachments?.FirstOrDefault(a => a.Id == id);
        RefuseOverTotal(desktop, ((payload ?? prior?.Payload)?.Length ?? 0) + LineChars(command, null),
            (prior?.Payload?.Length ?? 0) + LineChars(prior?.Command, null), "'payload' and 'command'");

        _layout.RecordAttachment(desktopId, id, kind,
            command: command,
            ownerProcessId: OptionalId(r, "ownerProcessId"),
            sourceKind: Text(r, "sourceKind", 64),
            sourceUri: Text(r, "sourceUri", MaxFieldChars),
            daemonInstanceId: Text(r, "daemonInstanceId", MaxFieldChars),
            payload: payload);
        if (desktop is not null) TerminalRecorded?.Invoke(id); // an unknown desktop records nothing
        return Done(ForDesktop(desktopId, new Dictionary<string, object?> { ["attachmentId"] = id }));
    }

    private static long LineChars(string? command, IReadOnlyList<string>? args) =>
        (command?.Length ?? 0) + (args?.Sum(a => a.Length + 1L) ?? 0);

    /// <summary>
    /// Refuses a write that takes the desktop over <see cref="MaxDesktopPayloadBytes"/>: <paramref name="now"/> is stored
    /// where <paramref name="was"/> was. One that does not grow the desktop is never refused, also where it is over already
    /// (a move brings a process in unchecked).
    /// </summary>
    private void RefuseOverTotal(DesktopSnapshot? desktop, long now, long was, string what)
    {
        if (desktop is null || now <= was) return;
        var others = desktop.Processes.Sum(p => LineChars(p.Command, p.Args) + LineChars(null, p.Waiting))
            + (desktop.Attachments?.Sum(a => (a.Payload?.Length ?? 0) + LineChars(a.Command, null)) ?? 0) - was;
        if (others + now > MaxDesktopPayloadBytes)
            throw new Invalid($"{what} would take this desktop over {MaxDesktopPayloadBytes} characters ({others} held, {now} more)", "too-large");
    }

    /// <summary>The user closed a terminal or chat a desktop showed; it may be a lost one. Told before the desktop forgets it: after that nothing leads to it.</summary>
    /// <remarks>With whether it is a chat.</remarks>
    internal Action<string, bool>? LostClosedByUser { get; set; }

    /// <summary>Not when the row goes for another reason the caller names: it moved to another host's desktop, or its terminal was reopened.</summary>
    private static bool ClosedByUser(JsonRpcRequest r) => r.GetStringParam("reason") is not ("moved" or "continued");

    private Outcome HandleForgetAttachment(JsonRpcRequest r)
    {
        var id = Id(r, "id");
        var (desktopId, kind) = _layout.ListDesktops().Desktops
            .SelectMany(d => d.Attachments ?? [], (d, a) => (d.Id, a)).Where(x => x.a.Id == id).Select(x => (x.Id, x.a.Kind)).FirstOrDefault();
        if (desktopId is not null && ClosedByUser(r)) LostClosedByUser?.Invoke(id, kind != DesktopAttachmentKinds.Pty);
        _layout.ForgetAttachment(id);
        return Done(ForDesktop(desktopId, new Dictionary<string, object?> { ["attachmentId"] = id }));
    }

    /// <summary>
    /// One window's change to a desktop's pane tabs. Announced with the resulting groups (attachment payloads are
    /// not in the rows), so every window shows the same tabs; the reply carries the same.
    /// </summary>
    private Outcome HandleChangePaneTabs(JsonRpcRequest r)
    {
        var desktopId = Id(r, "desktopId");
        if (r.GetParam("change") is not { ValueKind: JsonValueKind.Object } change) throw new Invalid("Missing 'change'");
        if (change.GetRawText().Length > MaxPayloadBytes) throw new Invalid("'change' is too large", "too-large");
        var state = _layout.ChangePaneTabs(desktopId, change);
        var paneTabs = new { seq = state.Seq, groups = state.Groups };
        return Done(new Change([], null, new Dictionary<string, object?> { ["desktopId"] = desktopId, ["paneTabs"] = paneTabs }),
            new { result = paneTabs });
    }

    // -- JSON helpers ---------------------------------------------------------

    private static string? JsonString(JsonElement el, string name, int max = MaxIdChars)
    {
        if (!el.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) return null;
        var s = v.GetString();
        if (s is not null && s.Length > max) throw TooLong(name);
        return s;
    }

    private static string BoundedId(JsonElement el, string name)
    {
        var s = JsonString(el, name);
        if (string.IsNullOrWhiteSpace(s) || s.Any(char.IsControl)) throw new Invalid($"Invalid '{name}'");
        return s;
    }

    private static int? JsonInt(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    /// <summary>The argv, or null. A non-string element rejects the whole list: an argv with a hole in it relaunches a different command.</summary>
    private static IReadOnlyList<string>? JsonArgs(JsonElement el, string name = "args")
    {
        if (!el.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array) return null;
        if (v.GetArrayLength() > LaunchLimits.MaxCommandLineChars) throw TooLong(name);
        var list = new List<string>(v.GetArrayLength());
        foreach (var item in v.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) return null;
            list.Add(item.GetString()!);
        }
        return list;
    }
}
