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
    private readonly bool _failRestore;
    private readonly Func<DesktopSnapshot, IReadOnlyList<DesktopProcessBinding>, Task>? _stopDesktop;
    private readonly HashSet<string> _shuttingDown = new();

    /// <summary>
    /// Test seam: with <c>BEAGLE_E2E_FAIL_RESTORE=1</c> in the backend's environment,
    /// <c>desktop:restore</c> answers <c>desktop:restore:error</c> exactly as a throwing
    /// <see cref="LayoutService.GetLayout"/> would. The real failure is a <c>SQLITE_BUSY</c> from
    /// two processes sharing one <c>sessions.db</c>, which an E2E run cannot provoke on demand;
    /// without a seam the retry/error UI is only ever exercised by unit tests.
    /// <para>Read once, at construction: an env var is process-wide and does not change under us.</para>
    /// </summary>
    internal const string FailRestoreEnvVar = "BEAGLE_E2E_FAIL_RESTORE";

    /// <summary>
    /// How many <c>desktop:restore</c> requests the seam fails before behaving normally. The value
    /// is a COUNT, not a flag: the frontend retries a failed restore three times on its own, so a
    /// seam that failed forever could only ever show the error panel, never prove that its Retry
    /// recovers. <c>BEAGLE_E2E_FAIL_RESTORE=3</c> exhausts the automatic retries and lets the
    /// user's Retry succeed; <c>=1</c> is absorbed by the automatic retries and shows nothing.
    /// </summary>
    private static readonly int FailRestoreCountFromEnvironment =
        int.TryParse(Environment.GetEnvironmentVariable(FailRestoreEnvVar), out var n) && n > 0 ? n : 0;

    private int _failuresRemaining;

    /// <param name="failRestore">
    /// Overrides the <see cref="FailRestoreEnvVar"/> seam. Injected rather than read from the
    /// environment in tests, so a test cannot depend on mutating a value another test already
    /// captured into a static.
    /// </param>
    public LayoutHandler(MessageSender sender, LayoutService layout, bool? failRestore = null,
        Func<DesktopSnapshot, IReadOnlyList<DesktopProcessBinding>, Task>? stopDesktop = null)
    {
        _sender = sender;
        _layout = layout;
        _stopDesktop = stopDesktop;
        _failRestore = failRestore ?? FailRestoreCountFromEnvironment > 0;
        // An injected `true` fails every request (the unit tests assert the error shape, not
        // recovery); the environment seam fails its configured count and then recovers.
        _failuresRemaining = failRestore is null ? FailRestoreCountFromEnvironment : (failRestore.Value ? int.MaxValue : 0);
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("desktop:restore", p => { HandleRestore(p); return Task.CompletedTask; });
        // desktop:requestLayout is gone: nothing in the frontend sent it, and nothing consumes the
        // desktop:layout broadcast it answered with — every layout mutation is optimistic-local
        // plus a granular command, and a mutation that needs the backend's contents gets an
        // explicit reply (desktop:reattached). See .claude/rules/message-naming.md, dead messages.

        register("desktop:create", p => { HandleCreate(p); return Task.CompletedTask; });
        // Closing a tab DETACHES. It used to delete the desktop, which left its sessions running
        // with nothing pointing at them. `desktop:close` keeps its name because it is what the
        // close affordance does; `desktop:shutdown` is the deliberate act that ends the work.
        register("desktop:close", p => { HandleDetach(p); return Task.CompletedTask; });
        register("desktop:reattach", p => { HandleReattach(p); return Task.CompletedTask; });
        register("desktop:shutdown", HandleShutdownAsync);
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
    }

    // -- Reads ----------------------------------------------------------------

    /// <summary>Allowlisted <c>desktop:restore:error</c> message. Never the exception's own text.</summary>
    internal const string RestoreFailed = "Could not load the saved desktop layout";

    /// <summary>
    /// Answers desktop:restore. The reply echoes the request's ids so the frontend can settle it
    /// through <c>rpc.ts</c> — with a silence deadline and a retry — instead of arming a one-shot
    /// subscriber that waits forever.
    ///
    /// <para>
    /// Every failure is answered too. <c>GetLayout()</c> reads SQLite, and the documented default
    /// is two processes sharing one <c>sessions.db</c>, so a <c>SQLITE_BUSY</c> throw is routine.
    /// It used to escape into the dispatcher's catch-all, which replies with the ids of a payload
    /// that carried none: the window stayed empty forever with no error and no retry affordance.
    /// </para>
    /// </summary>
    private void HandleRestore(JsonElement p)
    {
        var ids = RequestIds.From(p);
        Dictionary<string, object?> payload;
        try
        {
            if (_failRestore && Interlocked.Decrement(ref _failuresRemaining) >= 0)
                throw new InvalidOperationException($"{FailRestoreEnvVar} is set");
            payload = LayoutWire.ToRestoredPayload(_layout.GetLayout());
        }
        catch (Exception ex)
        {
            // Allowlisted text only (AGENTS.md security requirement 3); the detail goes to the log.
            DiagnosticLog.Log($"[LayoutHandler] desktop:restore failed: {ex}");
            _sender.ReplyError("desktop:restore", ids, RestoreFailed);
            return;
        }

        _sender.ReplyAs("desktop:restored", ids, payload);
    }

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
        // replacementId/replacementName: the stand-in tab the GUI rendered when this was its last
        // one, so the backend's replacement is that desktop rather than a second, unknown one.
        if (id is not null) _layout.DetachDesktop(id, Str(p, "replacementId"), Str(p, "replacementName"));
    }

    /// <summary>Allowlisted <c>desktop:reattach:error</c> messages — both echo nothing but the outcome.</summary>
    internal const string ReattachUnknownDesktop = "Unknown desktop";
    internal const string ReattachAlreadyAttached = "Desktop is already attached";
    internal const string ReattachMissingId = "desktop:reattach requires an id";

    private void HandleReattach(JsonElement p)
    {
        var ids = RequestIds.From(p);
        var id = Str(p, "id");
        if (id is null)
        {
            _sender.ReplyError("desktop:reattach", ids, ReattachMissingId);
            return;
        }

        // Only a real detached → attached transition is answered with desktop:reattached. The
        // frontend rebuilds the tab from that reply, so sending it for a desktop that was already
        // a tab replaced the live tab with a restore of itself, and for an unknown id rendered a
        // tab out of an empty desktops array.
        if (!_layout.ReattachDesktop(id))
        {
            _sender.ReplyError("desktop:reattach", ids,
                _layout.IsKnownDesktop(id) ? ReattachAlreadyAttached : ReattachUnknownDesktop);
            return;
        }

        // The tab has to be rebuilt client-side — processes re-bootstrapped, attachments
        // re-verified, transcript restored — and nothing renders the desktop:layout broadcast,
        // so answer with this desktop in the restored shape, stamped with the request's ids.
        // See LayoutWire.ToReattachedPayload.
        _sender.ReplyAs("desktop:reattached", ids, LayoutWire.ToReattachedPayload(id, _layout.GetLayout()));
    }

    /// <summary>
    /// Stops the persisted work first, including detached desktops after GUI death.
    /// A failed or unverified stop retains the layout so the user can retry.
    ///
    /// <para>
    /// With <c>force:true</c> the user has confirmed they want the desktop forgotten even though
    /// its work could not be verified stopped. An unreachable host (a decommissioned VM) or a
    /// legacy record whose owning daemon is gone makes every retry fail after the full connect
    /// deadline; without this the desktop was retained forever, with no way to clear it. Force
    /// deliberately skips the stop rather than timing out through it again, and forgets the rows.
    /// </para>
    /// </summary>
    private async Task HandleShutdownAsync(JsonElement p)
    {
        var ids = RequestIds.From(p);
        var id = Str(p, "id");
        if (id is null)
        {
            _sender.ReplyError("desktop:shutdown", ids, "Desktop shutdown requires an id");
            return;
        }
        var force = Bool(p, "force");
        lock (_shuttingDown)
        {
            if (!_shuttingDown.Add(id))
            {
                _sender.ReplyError("desktop:shutdown", ids, "Desktop shutdown is already in progress");
                return;
            }
        }
        try
        {
            var desktop = _layout.GetLayout().Desktops.FirstOrDefault(d => d.Id == id);
            if (desktop is not null)
            {
                var bindings = new List<DesktopProcessBinding>();
                if (p.TryGetProperty("bindings", out var bindingArray))
                {
                    if (bindingArray.ValueKind != JsonValueKind.Array)
                        throw new InvalidOperationException("Invalid desktop shutdown bindings");
                    foreach (var binding in bindingArray.EnumerateArray())
                    {
                        var processId = Str(binding, "id");
                        // A binding naming a process this layout snapshot does not know about is
                        // a race with addProcess, not a malformed request: the frontend can send
                        // a binding for a process that has not finished persisting yet, or one
                        // more binding than there are persisted processes for the same reason.
                        // Rejecting the whole shutdown over that race threw away every OTHER
                        // binding's information too; ignoring the unknown one and keeping the
                        // rest is safe because StopAsync already falls back to resolving a
                        // process without a live binding.
                        if (processId is null || !desktop.Processes.Any(process => process.Id == processId))
                        {
                            DiagnosticLog.Log(
                                $"[LayoutHandler] desktop:shutdown ignoring unknown process binding: {processId ?? "(missing id)"}");
                            continue;
                        }
                        bindings.Add(new(processId, Str(binding, "sessionId"), Str(binding, "sessionManagerId")));
                    }
                }
                if (force)
                {
                    // The user confirmed forgetting rows whose work could not be verified. Do not
                    // pass an expected snapshot: there was no stop to race, and a row the layout
                    // reports differently now is exactly the residue force exists to clear.
                    _layout.ShutdownDesktop(id);
                }
                else
                {
                    if (_stopDesktop is not null) await _stopDesktop(desktop, bindings);
                    else if (desktop.Processes.Count > 0 || desktop.Attachments?.Any(a =>
                        a.Kind is not ("widget" or "editor" or "viewer")) == true)
                        throw new InvalidOperationException("Desktop shutdown service is unavailable");
                    _layout.ShutdownDesktop(id, desktop);
                }
            }
            _sender.Reply("desktop:shutdown", ids, new Dictionary<string, object?> { ["id"] = id });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[LayoutHandler] desktop:shutdown failed: {ex}");
            _sender.ReplyError("desktop:shutdown", ids,
                "Could not stop all desktop work. The desktop was kept; reconnect it and retry.");
        }
        finally
        {
            lock (_shuttingDown) _shuttingDown.Remove(id);
        }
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
        _layout.UpdateProcess(processId, state: Str(p, "state"), pid: Int(p, "pid"), cwd: Str(p, "cwd"),
            daemonProcessId: Str(p, "daemonProcessId"),
            daemonInstanceId: Str(p, "daemonInstanceId"),
            sessionKey: Str(p, "sessionKey"));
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
        DaemonProcessId = Str(el, "daemonProcessId"),
        DaemonInstanceId = Str(el, "daemonInstanceId"),
        SessionKey = Str(el, "sessionKey"),
        Args = StrArray(el, "args"),
    };

    /// <summary>
    /// A string array property, or null when it is absent or not an array. Non-string elements
    /// are rejected as a whole rather than coerced: an argv with a hole in it would restart a
    /// different command than the one the user ran.
    /// </summary>
    private static IReadOnlyList<string>? StrArray(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array) return null;
        var list = new List<string>(v.GetArrayLength());
        foreach (var item in v.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) return null;
            list.Add(item.GetString()!);
        }
        return list;
    }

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
