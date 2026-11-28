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
internal sealed class DesktopRpcHandler : RpcHandlerBase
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

    public DesktopRpcHandler(LayoutService layout)
    {
        _layout = layout;
        Register("desktop.list", HandleList);
        Register("desktop.create", Mutate(HandleCreate));
        Register("desktop.detach", Mutate(HandleDetach));
        Register("desktop.reattach", HandleReattach);
        Register("desktop.shutdown", Mutate(HandleShutdown));
        Register("desktop.rename", Mutate(HandleRename));
        Register("desktop.reorder", Mutate(HandleReorder));
        Register("desktop.addProcess", Mutate(HandleAddProcess));
        Register("desktop.removeProcess", Mutate(HandleRemoveProcess));
        Register("desktop.setForeground", Mutate(HandleSetForeground));
        Register("desktop.updateProcess", Mutate(HandleUpdateProcess));
        Register("desktop.recordAttachment", Mutate(HandleRecordAttachment));
        Register("desktop.forgetAttachment", Mutate(HandleForgetAttachment));
    }

    // -- Plumbing -------------------------------------------------------------

    private sealed class Invalid(string message) : Exception(message);

    private Func<ServerClient, JsonRpcRequest, CancellationToken, Task> Mutate(Func<JsonRpcRequest, object> body) =>
        async (client, request, ct) =>
        {
            object result;
            try
            {
                result = body(request);
            }
            catch (Invalid bad)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, bad.Message, ct);
                return;
            }
            if (!request.IsNotification) await client.WriteResponseAsync(request.Id, result, ct);
        };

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
        return client.WriteResponseAsync(request.Id,
            new { daemonInstanceId = SessionServer.InstanceId, desktops }, ct);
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
        // Both false cases are told apart: the GUI answers "already a tab" and "unknown" differently.
        await client.WriteResponseAsync(request.Id, new
        {
            reattached,
            known = reattached || _layout.IsKnownDesktop(id),
            desktop = reattached ? _layout.ListDesktops().Desktops.FirstOrDefault(d => d.Id == id) : null,
        }, ct);
    }

    // -- Desktop mutations ----------------------------------------------------

    private object HandleCreate(JsonRpcRequest r)
    {
        var id = OptionalId(r, "id");
        var name = Text(r, "name", MaxNameChars);
        var existing = _layout.ListDesktops().Desktops;
        if (existing.Count >= MaxDesktops && (id is null || existing.All(d => d.Id != id)))
            throw new Invalid("Desktop limit reached");
        return new { id = _layout.CreateDesktop(name, id) };
    }

    private object HandleDetach(JsonRpcRequest r)
    {
        // What was live and blocked in it as it closed. Checked before anything is stored, like
        // every other field: kinds are short identifiers, counts are bounded.
        var summary = DesktopCloseSummary.Parse(r.GetParam("closeSummary"), out var summaryError);
        if (summaryError is not null) throw new Invalid(summaryError);
        _layout.DetachDesktop(Id(r, "id"), OptionalId(r, "replacementId"), Text(r, "replacementName", MaxNameChars),
            summary);
        return Ok;
    }

    private object HandleShutdown(JsonRpcRequest r)
    {
        _layout.ShutdownDesktop(Id(r, "id"));
        return Ok;
    }

    private object HandleRename(JsonRpcRequest r)
    {
        var name = Text(r, "name", MaxNameChars);
        if (string.IsNullOrWhiteSpace(name)) throw new Invalid("Invalid 'name'");
        _layout.RenameDesktop(Id(r, "id"), name);
        return Ok;
    }

    private object HandleReorder(JsonRpcRequest r)
    {
        if (GetIntParam(r, "fromIndex") is not int from || GetIntParam(r, "toIndex") is not int to
            || from < 0 || to < 0 || from >= MaxDesktops || to >= MaxDesktops)
            throw new Invalid("Invalid index");
        _layout.ReorderDesktop(from, to);
        return Ok;
    }

    // -- Process mutations ----------------------------------------------------

    private object HandleAddProcess(JsonRpcRequest r)
    {
        var desktopId = Id(r, "desktopId");
        if (r.GetParam("process") is not { ValueKind: JsonValueKind.Object } el) throw new Invalid("Missing 'process'");

        var desktop = _layout.ListDesktops().Desktops.FirstOrDefault(d => d.Id == desktopId);
        if (desktop is not null && desktop.Processes.Count >= MaxProcessesPerDesktop
            && desktop.Processes.All(p => p.Id != JsonString(el, "id")))
            throw new Invalid("Process limit reached");

        _layout.AddProcess(desktopId, new DesktopProcess
        {
            Id = BoundedId(el, "id"),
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
        return Ok;
    }

    private object HandleRemoveProcess(JsonRpcRequest r)
    {
        _layout.RemoveProcess(Id(r, "processId"));
        return Ok;
    }

    private object HandleSetForeground(JsonRpcRequest r)
    {
        _layout.SetForeground(Id(r, "desktopId"), Id(r, "processId"));
        return Ok;
    }

    private object HandleUpdateProcess(JsonRpcRequest r)
    {
        _layout.UpdateProcess(Id(r, "processId"),
            state: Text(r, "state", 64),
            pid: GetIntParam(r, "pid"),
            cwd: Text(r, "cwd", MaxFieldChars),
            daemonProcessId: Text(r, "daemonProcessId", MaxFieldChars),
            daemonInstanceId: Text(r, "daemonInstanceId", MaxFieldChars),
            sessionKey: Text(r, "sessionKey", MaxFieldChars),
            name: Text(r, "name", MaxNameChars));
        return Ok;
    }

    // -- Attachment mutations -------------------------------------------------

    /// <summary><c>kind</c> is required and never inferred: a row whose kind was guessed restores through the wrong path.</summary>
    private object HandleRecordAttachment(JsonRpcRequest r)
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
        return Ok;
    }

    private object HandleForgetAttachment(JsonRpcRequest r)
    {
        _layout.ForgetAttachment(Id(r, "id"));
        return Ok;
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
