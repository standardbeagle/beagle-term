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
/// <item><description><c>desktop.shutdown</c> forgets the rows only. Stopping the desktop's work is
/// the caller's job and must come first, as it is in <c>DesktopShutdown</c>: the layout knows which
/// processes a desktop had, not the live session ids needed to stop them.</description></item>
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
    internal const int MaxArgs = 256;
    internal const int MaxPayloadBytes = 4 * 1024 * 1024;

    private readonly LayoutService _layout;
    private readonly DesktopChangeFeed _feed = new();
    private readonly DesktopForwarding _forwarding;

    /// <summary>The live-update stream (tests read its revision).</summary>
    internal DesktopChangeFeed Feed => _feed;

    public DesktopRpcHandler(LayoutService layout)
    {
        _layout = layout;
        _forwarding = new DesktopForwarding(_feed);
        Register("desktop.list", HandleList);
        Register("desktop.create", Mutate("create", HandleCreate));
        Register("desktop.detach", Mutate("detach", HandleDetach));
        Register("desktop.reattach", HandleReattach);
        Register("desktop.shutdown", Mutate("shutdown", HandleShutdown));
        Register("desktop.rename", Mutate("rename", HandleRename));
        Register("desktop.reorder", Mutate("reorder", HandleReorder));
        Register("desktop.addProcess", Mutate("addProcess", HandleAddProcess));
        Register("desktop.removeProcess", Mutate("removeProcess", HandleRemoveProcess));
        Register("desktop.setForeground", Mutate("setForeground", HandleSetForeground));
        Register("desktop.updateProcess", Mutate("updateProcess", HandleUpdateProcess));
        Register("desktop.recordAttachment", Mutate("recordAttachment", HandleRecordAttachment));
        Register("desktop.forgetAttachment", Mutate("forgetAttachment", HandleForgetAttachment));
        Register("desktop.moveProcess", Mutate("moveProcess", HandleMoveProcess));
        Register("desktop.setPlacement", Mutate("setPlacement", HandleSetPlacement));
        // Live updates, window requests and cross-host forwarding (DesktopRpcHandler.Live.cs).
        Register("desktop.subscribe", HandleSubscribe);
        Register("desktop.focus", HandleFocus);
        Register("desktop.split", HandleSplit);
        Register("desktop.directory", HandleDirectory);
        Register("desktop.forward", HandleForward);
        Register("desktop.forwardResult", HandleForwardResult);
    }

    /// <summary>A disconnecting client's subscription, and any forward it was asked to perform, end with it.</summary>
    public void CleanupClient(string clientId)
    {
        _feed.Unsubscribe(clientId);
        _forwarding.ForgetWindow(clientId);
    }

    // -- Plumbing -------------------------------------------------------------

    private sealed class Invalid(string message) : Exception(message);

    /// <summary>
    /// What a write changed, for <c>desktop.changed</c>: the desktops whose RESULTING rows are sent,
    /// the ids removed, and op-specific fields. A null change announces nothing.
    /// </summary>
    private sealed record Change(IReadOnlyList<string> DesktopIds, IReadOnlyList<string>? Removed = null,
        IReadOnlyDictionary<string, object?>? Extra = null);

    private sealed record Outcome(object Result, Change? Change);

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
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, bad.Message, ct);
                return;
            }
            // Announced before the reply is written, on this chain: the revision order is the write order.
            long? rev = outcome.Change is { } change ? Publish(op, client.Id, OriginRequestId(request), change) : null;
            if (!request.IsNotification) await client.WriteResponseAsync(request.Id, WithRev(outcome.Result, rev), ct);
        };

    /// <summary>
    /// The caller's own request id (the GUI passes the frontend's correlation id), echoed as
    /// <c>origin.requestId</c> so the window that made an edit recognises its own echo. Opaque; bounded.
    /// </summary>
    private static string? OriginRequestId(JsonRpcRequest r)
    {
        var v = r.GetStringParam("originRequestId");
        return v is { Length: > 0 and <= MaxIdChars } && !v.Any(char.IsControl) ? v : null;
    }

    private long Publish(string op, string originClientId, string? originRequestId, Change change)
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
        return _feed.Publish(op, originClientId, originRequestId, fields);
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
        if (v.Length > max) throw new Invalid($"'{name}' is too long");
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
    internal IReadOnlyDictionary<string, (string Id, string Name)> DesktopsByDaemonProcess()
    {
        var map = new Dictionary<string, (string Id, string Name)>(StringComparer.Ordinal);
        try
        {
            foreach (var d in _layout.ListDesktops().Desktops)
            {
                foreach (var p in d.Processes)
                    if (p.DaemonProcessId is { Length: > 0 } pid) map[pid] = (d.Id, d.Name);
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
            return _layout.CreateDesktop(clean.Length > 0 ? clean : "window", Guid.NewGuid().ToString());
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
                // what `beaglectl desktop list --all-hosts` shows, and whom to name when an edit
                // cannot be forwarded. Empty when no window ever said.
                elsewhere = _forwarding.Directory,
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
            throw new Invalid("Desktop limit reached");
        var made = _layout.CreateDesktop(name, id);
        return Done(ForDesktop(made), new { id = made });
    }

    private Outcome HandleDetach(JsonRpcRequest r)
    {
        // What was live and blocked in it as it closed. Checked before anything is stored, like
        // every other field: kinds are short identifiers, counts are bounded.
        var summary = DesktopCloseSummary.Parse(r.GetParam("closeSummary"), out var summaryError);
        if (summaryError is not null) throw new Invalid(summaryError);
        var id = Id(r, "id");
        var replacementId = OptionalId(r, "replacementId");
        _layout.DetachDesktop(id, replacementId, Text(r, "replacementName", MaxNameChars), summary);
        return Done(new Change(replacementId is null ? [id] : [id, replacementId]));
    }

    private Outcome HandleShutdown(JsonRpcRequest r)
    {
        var id = Id(r, "id");
        _layout.ShutdownDesktop(id);
        return Done(new Change([], [id], new Dictionary<string, object?> { ["desktopId"] = id }));
    }

    private Outcome HandleRename(JsonRpcRequest r)
    {
        var name = Text(r, "name", MaxNameChars);
        if (string.IsNullOrWhiteSpace(name)) throw new Invalid("Invalid 'name'");
        var id = Id(r, "id");
        _layout.RenameDesktop(id, name);
        return Done(ForDesktop(id));
    }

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
            throw new Invalid("Process limit reached");

        var processId = BoundedId(el, "id");
        // A re-add from another desktop moves the process: both desktops' rows change.
        var from = _layout.ListDesktops().Desktops.FirstOrDefault(d => d.Processes.Any(p => p.Id == processId))?.Id;
        _layout.AddProcess(desktopId, new DesktopProcess
        {
            Id = processId,
            DesktopId = desktopId,
            Name = JsonString(el, "name", MaxNameChars) ?? "",
            Type = JsonString(el, "type", 64) ?? "powershell",
            Command = JsonString(el, "command", MaxFieldChars),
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
            Args = JsonArgs(el),
        });
        return Done(new Change(from is null || from == desktopId ? [desktopId] : [desktopId, from], null,
            ProcessField(processId)));
    }

    private Outcome HandleRemoveProcess(JsonRpcRequest r)
    {
        var processId = Id(r, "processId");
        var desktopId = DesktopOfProcess(processId);
        _layout.RemoveProcess(processId);
        return Done(ForDesktop(desktopId, ProcessField(processId)));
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
        _layout.UpdateProcess(processId,
            state: Text(r, "state", 64),
            pid: GetIntParam(r, "pid"),
            cwd: Text(r, "cwd", MaxFieldChars),
            daemonProcessId: Text(r, "daemonProcessId", MaxFieldChars),
            daemonInstanceId: Text(r, "daemonInstanceId", MaxFieldChars),
            sessionKey: Text(r, "sessionKey", MaxFieldChars),
            name: Text(r, "name", MaxNameChars));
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
            throw new Invalid("Process limit reached");
        var from = _layout.MoveProcess(processId, toDesktopId) ?? throw new Invalid("Unknown process");
        return Done(new Change(from == toDesktopId ? [toDesktopId] : [toDesktopId, from], null,
            new Dictionary<string, object?> { ["processId"] = processId, ["fromDesktopId"] = from }),
            new { ok = true, fromDesktopId = from });
    }

    /// <summary>
    /// Pane or drawer, and a pinned size. <c>placement</c> is <c>pane</c> | <c>drawer</c> (omitted:
    /// unchanged); <c>size</c> is a percent, 1-100; <c>pinned</c> a bool. An unknown process is an error.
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
        if (kind is null && size is null && pinned is null) throw new Invalid("Nothing to set");
        var desktopId = _layout.SetPlacement(processId, kind, size, pinned) ?? throw new Invalid("Unknown process");
        return Done(ForDesktop(desktopId, ProcessField(processId)));
    }

    private static Dictionary<string, object?> ProcessField(string? processId) => new() { ["processId"] = processId };

    private string? DesktopOfProcess(string processId) =>
        _layout.ListDesktops().Desktops.FirstOrDefault(d => d.Processes.Any(p => p.Id == processId))?.Id;

    // -- Attachment mutations -------------------------------------------------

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
            if (payload.Length > MaxPayloadBytes) throw new Invalid("'payload' is too large");
        }

        var desktop = _layout.ListDesktops().Desktops.FirstOrDefault(d => d.Id == desktopId);
        if (desktop?.Attachments is { } existing && existing.Count >= MaxAttachmentsPerDesktop
            && existing.All(a => a.Id != id))
            throw new Invalid("Attachment limit reached");

        _layout.RecordAttachment(desktopId, id, kind,
            command: Text(r, "command", MaxFieldChars),
            ownerProcessId: OptionalId(r, "ownerProcessId"),
            sourceKind: Text(r, "sourceKind", 64),
            sourceUri: Text(r, "sourceUri", MaxFieldChars),
            daemonInstanceId: Text(r, "daemonInstanceId", MaxFieldChars),
            payload: payload);
        return Done(ForDesktop(desktopId, new Dictionary<string, object?> { ["attachmentId"] = id }));
    }

    private Outcome HandleForgetAttachment(JsonRpcRequest r)
    {
        var id = Id(r, "id");
        var desktopId = _layout.ListDesktops().Desktops
            .FirstOrDefault(d => d.Attachments?.Any(a => a.Id == id) == true)?.Id;
        _layout.ForgetAttachment(id);
        return Done(ForDesktop(desktopId, new Dictionary<string, object?> { ["attachmentId"] = id }));
    }

    // -- JSON helpers ---------------------------------------------------------

    private static string? JsonString(JsonElement el, string name, int max = MaxIdChars)
    {
        if (!el.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) return null;
        var s = v.GetString();
        if (s is not null && s.Length > max) throw new Invalid($"'{name}' is too long");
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
    private static IReadOnlyList<string>? JsonArgs(JsonElement el)
    {
        if (!el.TryGetProperty("args", out var v) || v.ValueKind != JsonValueKind.Array) return null;
        if (v.GetArrayLength() > MaxArgs) throw new Invalid("'args' is too long");
        var list = new List<string>(v.GetArrayLength());
        foreach (var item in v.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) return null;
            var s = item.GetString()!;
            if (s.Length > MaxFieldChars) throw new Invalid("'args' entry is too long");
            list.Add(s);
        }
        return list;
    }
}
