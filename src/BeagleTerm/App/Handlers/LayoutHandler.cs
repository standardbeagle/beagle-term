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
        register("desktop:close", p => { HandleClose(p); return Task.CompletedTask; });
        register("desktop:rename", p => { HandleRename(p); return Task.CompletedTask; });
        register("desktop:reorder", p => { HandleReorder(p); return Task.CompletedTask; });
        register("desktop:setActive", p => { HandleSetActive(p); return Task.CompletedTask; });

        register("desktop:addProcess", p => { HandleAddProcess(p); return Task.CompletedTask; });
        register("desktop:removeProcess", p => { HandleRemoveProcess(p); return Task.CompletedTask; });
        register("desktop:setForeground", p => { HandleSetForeground(p); return Task.CompletedTask; });
        register("desktop:updateProcess", p => { HandleUpdateProcess(p); return Task.CompletedTask; });

        register("desktop:recordPtySession", p => { HandleRecordPtySession(p); return Task.CompletedTask; });
        register("desktop:forgetPtySession", p => { HandleForgetPtySession(p); return Task.CompletedTask; });

        // Agent chats use the same desktop linkage as inline PTYs (one table, distinguished by
        // kind) but their own messages, because the restore paths differ: a PTY is reattached in
        // the process id-space, an agent chat through acp:attach.
        register("desktop:recordAgentSession", p => { HandleRecordAgentSession(p); return Task.CompletedTask; });
        register("desktop:forgetAgentSession", p => { HandleForgetPtySession(p); return Task.CompletedTask; });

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

    private void HandleClose(JsonElement p)
    {
        var id = Str(p, "id");
        if (id is not null) _layout.CloseDesktop(id);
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

    private void HandleRecordPtySession(JsonElement p)
    {
        var desktopId = Str(p, "desktopId");
        var sessionId = Str(p, "sessionId");
        if (desktopId is null || sessionId is null) return;

        _layout.RecordPtySession(
            desktopId,
            sessionId,
            Str(p, "command") ?? "",
            Str(p, "ownerProcessId"),
            Str(p, "sourceKind"),
            Str(p, "sourceUri"),
            daemonInstanceId: Str(p, "daemonInstanceId"));
    }

    private void HandleRecordAgentSession(JsonElement p)
    {
        var desktopId = Str(p, "desktopId");
        var sessionId = Str(p, "sessionId");
        if (desktopId is null || sessionId is null) return;

        // Defaulted, never inferred: a row whose kind we guessed would be restored through the
        // wrong RPC surface, which cannot find the session and silently drops the chat.
        var kind = Str(p, "kind") ?? "acp";

        _layout.RecordPtySession(
            desktopId,
            sessionId,
            Str(p, "command") ?? "",
            Str(p, "ownerProcessId"),
            Str(p, "sourceKind"),
            Str(p, "sourceUri"),
            kind,
            Str(p, "daemonInstanceId"));
    }

    private void HandleForgetPtySession(JsonElement p)
    {
        var sessionId = Str(p, "sessionId");
        if (sessionId is not null) _layout.ForgetPtySession(sessionId);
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

    private static int? Int(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

    private static bool Bool(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True);
}
