using System.Text.Json;
using BeagleTerm.Layout;
using BeagleTerm.Store;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Inbound desktop:* command handler. Translates frontend intent into mutations
/// on the authoritative <see cref="LayoutService"/>. Mutations raise
/// <c>LayoutService.LayoutChanged</c>, which <see cref="EventBridge"/> broadcasts
/// as <c>desktop:layout</c>; this handler only replies directly to read requests
/// (restore / requestLayout) that do not themselves mutate state.
///
/// Replaces the dead <c>DesktopHandler</c> and the desktop persistence that was
/// previously split into <c>ProfileMessageHandler</c>. The frontend is now a thin
/// renderer of layout state owned here on the backend.
/// </summary>
internal sealed class LayoutHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly LayoutService _layout;

    public LayoutHandler(MessageSender sender, LayoutService layout)
    {
        _sender = sender;
        _layout = layout;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("desktop:restore", p => { HandleRestore(); return Task.CompletedTask; });
        register("desktop:requestLayout", p => { HandleRequestLayout(); return Task.CompletedTask; });

        register("desktop:create", p => { HandleCreate(p); return Task.CompletedTask; });
        // Closing a tab DETACHES. It used to delete the desktop, which left its sessions running
        // with nothing pointing at them. `desktop:close` keeps its name because it is what the
        // close affordance does; `desktop:shutdown` is the deliberate act that ends the work.
        register("desktop:close", p => { HandleDetach(p); return Task.CompletedTask; });
        register("desktop:reattach", p => { HandleReattach(p); return Task.CompletedTask; });
        register("desktop:shutdown", p => { HandleShutdown(p); return Task.CompletedTask; });
        register("desktop:rename", p => { HandleRename(p); return Task.CompletedTask; });
        register("desktop:reorder", p => { HandleReorder(p); return Task.CompletedTask; });
        register("desktop:setActive", p => { HandleSetActive(p); return Task.CompletedTask; });

        register("desktop:addProcess", p => { HandleAddProcess(p); return Task.CompletedTask; });
        register("desktop:removeProcess", p => { HandleRemoveProcess(p); return Task.CompletedTask; });
        register("desktop:setForeground", p => { HandleSetForeground(p); return Task.CompletedTask; });
        register("desktop:updateProcess", p => { HandleUpdateProcess(p); return Task.CompletedTask; });

        // One command pair for every kind of thing a desktop displays but does not own as a
        // process — inline PTYs, agent chats, widget panels. It replaced four messages
        // (recordPtySession/forgetPtySession/recordAgentSession/forgetAgentSession) of which two
        // were already aliases of one handler, and which would have become six for widget panels.
        register("desktop:recordAttachment", p => { HandleRecordAttachment(p); return Task.CompletedTask; });
        register("desktop:forgetAttachment", p => { HandleForgetAttachment(p); return Task.CompletedTask; });

        // Compatibility: bulk snapshot push from the legacy frontend persist path.
        register("desktop:layout-changed", p => { HandleLayoutChanged(p); return Task.CompletedTask; });
    }

    // -- Reads ----------------------------------------------------------------

    private void HandleRestore()
        => _sender.Send("desktop:restored", LayoutWire.ToRestoredPayload(_layout.GetLayout()));

    private void HandleRequestLayout()
        => _sender.Send("desktop:layout", LayoutWire.ToLayoutPayload(_layout.GetLayout()));

    // -- Desktop commands -----------------------------------------------------

    private void HandleCreate(JsonElement p)
    {
        var name = Str(p, "name");
        var id = Str(p, "id");
        _layout.CreateDesktop(name, id);
    }

    private void HandleDetach(JsonElement p)
    {
        var id = Str(p, "id");
        if (id is not null) _layout.DetachDesktop(id);
    }

    private void HandleReattach(JsonElement p)
    {
        var id = Str(p, "id");
        if (id is not null) _layout.ReattachDesktop(id);
    }

    /// <summary>
    /// Forgets a desktop. The client ends its work first — the layout knows which processes a
    /// desktop had but not the live session ids needed to stop them — so this is the last step,
    /// not the whole operation.
    /// </summary>
    private void HandleShutdown(JsonElement p)
    {
        var id = Str(p, "id");
        if (id is not null) _layout.ShutdownDesktop(id);
    }

    private void HandleRename(JsonElement p)
    {
        var id = Str(p, "id");
        var name = Str(p, "name");
        if (id is not null && name is not null) _layout.RenameDesktop(id, name);
    }

    private void HandleReorder(JsonElement p)
    {
        var from = Int(p, "fromIndex");
        var to = Int(p, "toIndex");
        if (from is not null && to is not null) _layout.ReorderDesktop(from.Value, to.Value);
    }

    private void HandleSetActive(JsonElement p)
    {
        var id = Str(p, "id");
        if (id is not null) _layout.SetActiveDesktop(id);
    }

    // -- Process commands -----------------------------------------------------

    private void HandleAddProcess(JsonElement p)
    {
        var desktopId = Str(p, "desktopId");
        if (desktopId is null || !p.TryGetProperty("process", out var procEl)) return;
        _layout.AddProcess(desktopId, ParseProcess(procEl, desktopId));
    }

    private void HandleRemoveProcess(JsonElement p)
    {
        var processId = Str(p, "processId");
        if (processId is not null) _layout.RemoveProcess(processId);
    }

    private void HandleSetForeground(JsonElement p)
    {
        var desktopId = Str(p, "desktopId");
        var processId = Str(p, "processId");
        if (desktopId is not null && processId is not null) _layout.SetForeground(desktopId, processId);
    }

    private void HandleUpdateProcess(JsonElement p)
    {
        var processId = Str(p, "processId");
        if (processId is null) return;
        _layout.UpdateProcess(processId, state: Str(p, "state"), pid: Int(p, "pid"), cwd: Str(p, "cwd"));
    }

    /// <summary>
    /// Records an attachment. <c>kind</c> is required and never inferred: a row whose kind was
    /// guessed is restored through the wrong path, which cannot find it and silently drops it.
    /// </summary>
    private void HandleRecordAttachment(JsonElement p)
    {
        var desktopId = Str(p, "desktopId");
        var id = Str(p, "id");
        var kind = Str(p, "kind");
        if (desktopId is null || id is null || kind is null) return;

        _layout.RecordAttachment(
            desktopId,
            id,
            kind,
            command: Str(p, "command"),
            ownerProcessId: Str(p, "ownerProcessId"),
            sourceKind: Str(p, "sourceKind"),
            sourceUri: Str(p, "sourceUri"),
            daemonInstanceId: Str(p, "daemonInstanceId"),
            // Stored verbatim. The layout does not interpret a kind's own fields — see
            // LayoutService.RecordAttachment.
            payload: RawObject(p, "payload"));
    }

    private void HandleForgetAttachment(JsonElement p)
    {
        var id = Str(p, "id");
        if (id is not null) _layout.ForgetAttachment(id);
    }

    // -- Compatibility bulk push ----------------------------------------------

    private void HandleLayoutChanged(JsonElement p)
    {
        try
        {
            HandleLayoutChangedCore(p);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Layout] layout-changed FAILED: {ex.Message}");
        }
    }

    private void HandleLayoutChangedCore(JsonElement p)
    {
        if (!p.TryGetProperty("desktops", out var desktopsEl) || desktopsEl.ValueKind != JsonValueKind.Array)
            return;

        var inputs = new List<DesktopInput>();
        string? activeId = null;
        foreach (var dEl in desktopsEl.EnumerateArray())
        {
            var id = Str(dEl, "id");
            if (id is null) continue;
            var name = Str(dEl, "name") ?? "Desktop";
            if (Bool(dEl, "isActive")) activeId = id;

            var procs = new List<DesktopProcess>();
            if (dEl.TryGetProperty("processes", out var procsEl) && procsEl.ValueKind == JsonValueKind.Array)
                foreach (var procEl in procsEl.EnumerateArray())
                {
                    var pid = Str(procEl, "id");
                    if (pid is not null) procs.Add(ParseProcess(procEl, id));
                }

            inputs.Add(new DesktopInput(id, name, procs));
        }

        _layout.ReplaceLayout(inputs, activeId);
    }

    // -- Parsing helpers ------------------------------------------------------

    private static DesktopProcess ParseProcess(JsonElement el, string desktopId) => new()
    {
        Id = Str(el, "id")!,
        DesktopId = desktopId,
        Name = Str(el, "name") ?? "",
        Type = Str(el, "type") ?? "powershell",
        Command = Str(el, "command"),
        ConnectionProfileId = Str(el, "connectionProfileId"),
        SourceKind = Str(el, "sourceKind"),
        SourceUri = Str(el, "sourceUri"),
        Cwd = Str(el, "cwd"),
        State = Str(el, "state") ?? "running",
        Pid = Int(el, "pid"),
        IsForeground = Bool(el, "isForeground"),
        SortOrder = Int(el, "sortOrder") ?? 0,
    };

    private static string? Str(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>
    /// The raw JSON text of an object property, for payloads the layout stores without reading.
    /// Only objects are accepted: a scalar or array would round-trip fine but signals that a caller
    /// meant something else, and storing it would push the surprise out to restore.
    /// </summary>
    private static string? RawObject(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object
            ? v.GetRawText()
            : null;

    private static int? Int(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

    private static bool Bool(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True);
}
