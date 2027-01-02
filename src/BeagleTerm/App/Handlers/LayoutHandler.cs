using System.Text.Json;
using BeagleTerm.Layout;
using BeagleTerm.Store;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Inbound desktop:* command handler. Translates frontend intent into mutations
/// on the authoritative <see cref="LayoutService"/>, off the transport read thread and in
/// arrival order. A mutation is answered only when it carries a correlation id; reads
/// (restore / reattach) always answer.
///
/// Replaces the dead <c>DesktopHandler</c> and the desktop persistence that was
/// previously split into <c>ProfileMessageHandler</c>. The frontend is now a thin
/// renderer of layout state owned here on the backend.
/// </summary>
internal sealed class LayoutHandler : IMessageHandler
{
    /// <summary>Ends a desktop's work that its owner's daemon cannot reach (<see cref="DesktopShutdown.StopAsync"/>).</summary>
    internal delegate Task<DesktopStopOutcome> StopDesktop(DesktopSnapshot desktop, IReadOnlyList<DesktopProcessBinding> bindings,
        DesktopWorkOwner? owner, IReadOnlySet<string> forget);

    private readonly MessageSender _sender;
    private readonly IDesktopBackend _layout;
    private readonly bool _failRestore;
    private readonly StopDesktop? _stopDesktop;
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
        StopDesktop? stopDesktop = null)
        : this(sender, new LocalDesktopBackend(layout), failRestore, stopDesktop)
    {
    }

    public LayoutHandler(MessageSender sender, IDesktopBackend layout, bool? failRestore = null,
        StopDesktop? stopDesktop = null)
    {
        _sender = sender;
        _layout = layout;
        _queues = new HostQueues(layout.OwnerOf);
        _stopDesktop = stopDesktop;
        _failRestore = failRestore ?? FailRestoreCountFromEnvironment > 0;
        // An injected `true` fails every request (the unit tests assert the error shape, not
        // recovery); the environment seam fails its configured count and then recovers.
        _failuresRemaining = failRestore is null ? FailRestoreCountFromEnvironment : (failRestore.Value ? int.MaxValue : 0);
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("desktop:restore", p => _queues.RunRestore(() => HandleRestore(p), Time));
        // desktop:requestLayout is gone: nothing in the frontend sent it, and nothing consumes the
        // desktop:layout broadcast it answered with — every layout mutation is optimistic-local
        // plus a granular command, and a mutation that needs the backend's contents gets an
        // explicit reply (desktop:reattached). See .claude/rules/message-naming.md, dead messages.

        // One host's desktops, answered even when the host cannot be asked: a host that is down
        // is a status the sidebar greys out, not an error to retry into a spinner.
        // NOT on the layout queue: it reads ANOTHER daemon, and a host that is slow to answer must
        // not hold up a restore or a layout write behind it (HostQueues).
        register("desktop:list", HandleList);
        register("process:unplaced", HandleUnplaced);

        register("desktop:create", p => { var asked = _layout.AskFront(); return Command("desktop:create", p, q => HandleCreate(q, asked)); });
        // Closing a tab DETACHES. It used to delete the desktop, which left its sessions running
        // with nothing pointing at them. `desktop:close` keeps its name because it is what the
        // close affordance does; `desktop:shutdown` is the deliberate act that ends the work.
        register("desktop:close", p => Command("desktop:close", p, HandleDetach));
        register("desktop:reattach", p => { var asked = _layout.AskFront(); return _queues.Run("desktop:reattach", p, () => HandleReattach(p, asked)); });
        register("desktop:shutdown", HandleShutdownAsync);
        register("desktop:shutdownPreview", HandleShutdownPreviewAsync);
        register("desktop:rename", p => Command("desktop:rename", p, HandleRename));
        register("desktop:setHomeHost", p => Command("desktop:setHomeHost", p, HandleSetHomeHost));
        register("desktop:reorder", p => Command("desktop:reorder", p, HandleReorder));
        register("desktop:setActive", p => { var asked = _layout.AskFront(); return Command("desktop:setActive", p, q => HandleSetActive(q, asked)); });

        register("desktop:addProcess", p => Command("desktop:addProcess", p, HandleAddProcess));
        register("desktop:removeProcess", p => Command("desktop:removeProcess", p, HandleRemoveProcess));
        register("desktop:setForeground", p => Command("desktop:setForeground", p, HandleSetForeground));
        register("desktop:updateProcess", p => Command("desktop:updateProcess", p, HandleUpdateProcess));

        // One command pair for every kind of thing a desktop displays but does not own as a
        // process — inline PTYs, agent chats, widget panels. It replaced four messages
        // (recordPtySession/forgetPtySession/recordAgentSession/forgetAgentSession) of which two
        // were already aliases of one handler, and which would have become six for widget panels.
        register("desktop:recordAttachment", p => Command("desktop:recordAttachment", p, HandleRecordAttachment));
        register("desktop:forgetAttachment", p => Command("desktop:forgetAttachment", p, HandleForgetAttachment));

        // The pane tab groups: a change for the owner to apply, answered with what it holds then.
        register("desktop:changePaneTabs", p => _queues.Run("desktop:changePaneTabs", p, () => HandleChangePaneTabsAsync(p)));

        // Where a process sits (pane or drawer) and moving it between desktops. Both used to be the
        // window's own business (the dock was a ui:pref); they are the owning daemon's now, so a CLI
        // on any host can do them and every window sees it (desktop.changed).
        register("desktop:moveProcess", p => Command("desktop:moveProcess", p, HandleMoveProcess));
        register("desktop:setPlacement", p => Command("desktop:setPlacement", p, HandleSetPlacement));
        // The dock's columns (preview / compact) are the desktop's too: every window shows the same ones.
        register("desktop:setDockColumns", p => Command("desktop:setDockColumns", p, HandleSetDockColumns));
        // The CLI (docs/features/cli.md): relayed to the daemon that owns the console's desktop, which decides
        // (ConsoleOps). Queued with every other layout write, so an accept is ordered after the add that made its
        // machine.
        // Desktop layouts as files: the daemon on the repository's host reads, writes and opens them.
        foreach (var op in ConsoleOps.All.Concat(LayoutFileOps.All))
        {
            var method = "desktop:" + op;
            register(method, p => _queues.Run(method, p, () => HandleConsoleOpAsync(method, op, p)));
        }
    }

    /// <summary>Allowlisted text for a console op that did not reach its owner.</summary>
    internal const string ConsoleOpFailed = "The console could not be updated";

    /// <summary>The same for a call about a layout file.</summary>
    internal const string LayoutFileOpFailed = "The layout could not be read or written";

    private async Task HandleConsoleOpAsync(string method, string op, JsonElement p)
    {
        var ids = RequestIds.From(p);
        Dictionary<string, object?> result;
        try
        {
            DesktopOrigin.RequestId.Value = OriginOf(p) ?? ids.CorrelationId;
            result = MessageSenderReplyExtensions.Flatten(await _layout.ConsoleAsync(op, p).ConfigureAwait(false));
            // The window draws the desktop from this, as it does a reattached one.
            if (op == "openLayout" && result.GetValueOrDefault("id") is JsonElement { ValueKind: JsonValueKind.String } opened
                && await _layout.FindDesktopAsync(opened.GetString()!).ConfigureAwait(false) is { } made)
                result["desktops"] = new[] { LayoutWire.ToDesktop(made, null) };
        }
        catch (ConsoleOpException refused)
        {
            // The owner's own refusal: fixed text and a reason word the window switches on.
            _sender.ReplyAs(MessageSenderReplyExtensions.ErrorType(method), ids,
                new Dictionary<string, object?> { ["error"] = refused.Message, ["reason"] = refused.Reason });
            return;
        }
        catch (DesktopHostException ex)
        {
            var reason = ex.Unsupported ? "unsupported" : ex.Reason;
            var message = ex.Refusal?.Message is { Length: > 0 } m && reason is not null ? m : ex.Message;
            _sender.ReplyAs(MessageSenderReplyExtensions.ErrorType(method), ids,
                new Dictionary<string, object?> { ["error"] = message, ["reason"] = reason });
            return;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[LayoutHandler] {method} failed: {ex}");
            _sender.ReplyError(method, ids, LayoutFileOps.All.Contains(op) ? LayoutFileOpFailed : ConsoleOpFailed);
            return;
        }
        _sender.Reply(method, ids, result);
    }

    private async Task HandleChangePaneTabsAsync(JsonElement p)
    {
        const string method = "desktop:changePaneTabs";
        var ids = RequestIds.From(p);
        try
        {
            var desktopId = Str(p, "desktopId");
            if (string.IsNullOrEmpty(desktopId) || !p.TryGetProperty("change", out var change) || change.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("desktopId and change are required");
            DesktopOrigin.RequestId.Value = OriginOf(p) ?? ids.CorrelationId;
            var state = await _layout.ChangePaneTabsAsync(desktopId, change).ConfigureAwait(false);
            _sender.Reply(method, ids, MessageSenderReplyExtensions.Flatten(state));
        }
        catch (DesktopHostException ex) when (ex.Unsupported)
        {
            // An older daemon: the window keeps its tabs to itself.
            _sender.ReplyAs(MessageSenderReplyExtensions.ErrorType(method), ids,
                new Dictionary<string, object?> { ["error"] = LayoutWriteFailed, ["reason"] = "unsupported" });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[LayoutHandler] {method} failed: {ex}");
            _sender.ReplyError(method, ids, WhyNotSaved(ex));
        }
    }

    private Task HandleSetDockColumns(JsonElement p)
    {
        var desktopId = Str(p, "desktopId");
        if (string.IsNullOrEmpty(desktopId)) throw new ArgumentException("desktopId is required");
        if (!p.TryGetProperty("columns", out var arr) || arr.ValueKind != JsonValueKind.Array
            || arr.GetArrayLength() > DockColumns.MaxColumns)
            throw new ArgumentException("columns is required");
        var columns = arr.EnumerateArray()
            .Select(c => new DockColumn(c.ValueKind == JsonValueKind.Object ? Str(c, "id") ?? "" : "",
                c.ValueKind == JsonValueKind.Object ? Str(c, "type") ?? "" : ""))
            .ToList();
        if (DockColumns.Validate(columns) is { } why) throw new ArgumentException(why);
        return _layout.SetDockColumnsAsync(desktopId, columns);
    }

    private Task HandleMoveProcess(JsonElement p)
    {
        var processId = Str(p, "processId");
        var toDesktopId = Str(p, "toDesktopId");
        if (string.IsNullOrEmpty(processId) || string.IsNullOrEmpty(toDesktopId))
            throw new ArgumentException("processId and toDesktopId are required");
        return _layout.MoveProcessAsync(processId, toDesktopId);
    }

    private Task HandleSetPlacement(JsonElement p)
    {
        var processId = Str(p, "processId");
        if (string.IsNullOrEmpty(processId)) throw new ArgumentException("processId is required");
        var placement = Str(p, "placement");
        int? size = p.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt32(out var n) ? n : null;
        bool? pinned = p.TryGetProperty("pinned", out var pn) && pn.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? pn.GetBoolean() : null;
        var column = Str(p, "column");
        if (column is not null && !DockColumns.IsValidId(column)) throw new ArgumentException("Invalid column");
        return _layout.SetPlacementAsync(processId, placement, size, pinned, column);
    }

    // -- The command queue ----------------------------------------------------

    /// <summary>Allowlisted <c>{method}:error</c> text for a layout write that did not land.</summary>
    internal const string LayoutWriteFailed = "The desktop layout could not be saved";

    /// <summary>
    /// Why a write did not land, in this app's own words. The owner's refusal names its reason with a fixed word; its text
    /// is written for the log, may be another computer's, and is never shown. Any other fault is <see cref="LayoutWriteFailed"/>.
    /// </summary>
    internal static string WhyNotSaved(Exception ex)
    {
        if (ex is not DesktopHostException { Refusal: { Code: JsonRpcProtocol.InvalidParams } refusal } refused) return LayoutWriteFailed;
        return refused.Reason switch
        {
            "too-long" => (refusal.Data is { } data ? Str(data, "field") : null) switch
            {
                "args" or "command" => "The command line is too long to keep",
                "name" => "The name is too long to keep",
                "cwd" => "The folder's path is too long to keep",
                _ => "Part of it is too long to keep",
            },
            "too-large" => "It holds more than can be kept with a desktop",
            "desktop-full" => "The desktop is full",
            "too-many-desktops" => "There are too many desktops",
            _ => "The session server that keeps this desktop refused it",
        };
    }

    /// <summary>
    /// Layout work runs OFF the transport read thread, one item at a time and in arrival order for each host.
    ///
    /// <para>
    /// Every one of these is SQLite I/O — a full reload of every desktop, process and attachment,
    /// then a transactional write — and the handlers used to run it synchronously from the
    /// dispatcher, on the thread that reads every later message, keystrokes included. A database
    /// locked by another process (the installed app shares <c>sessions.db</c> by default) held
    /// that thread for the driver's whole busy wait. Merely yielding would reorder them: an
    /// <c>addProcess</c> followed at once by an <c>updateProcess</c> must not have the update find
    /// no process. Hence a FIFO chain a host; enqueueing it is all the read thread does.
    /// </para>
    /// </summary>
    private readonly HostQueues _queues;

    /// <summary>The clock a restore waits by, for tests.</summary>
    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>
    /// A layout mutation, queued. A request that carries a correlation id is answered
    /// (<c>{method}:result</c>, or <c>{method}:error</c> with allowlisted text) so the frontend's
    /// optimistic change can learn it did not land; the failures used to reach nobody, and the
    /// window went on showing a layout the database did not hold. One without ids gets no reply —
    /// it would be a broadcast nobody could attribute.
    /// </summary>
    private Task Command(string method, JsonElement p, Func<JsonElement, Task> mutation)
    {
        var ids = RequestIds.From(p);
        return _queues.Run(method, p, async () =>
        {
            try
            {
                // The daemon echoes it in desktop.changed's origin, so this window knows its own edit.
                // The frontend mints `originRequestId` for exactly this (layout-commands.ts); a
                // command sent without one falls back to its correlation id.
                DesktopOrigin.RequestId.Value = OriginOf(p) ?? ids.CorrelationId;
                await mutation(p).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Log($"[LayoutHandler] {method} failed: {ex}");
                // A host that is away: the page may keep the change for it (`delivery:give`), so it is told which.
                if (ids.CorrelationId is not null)
                    if (ex is DesktopHostException { Away: { } host })
                        ReplyScope.ForMethod(_sender, method, ids).Error(LayoutWriteFailed, BridgeRequestPipeline.Unreachable, new Dictionary<string, object?> { ["host"] = host });
                    else _sender.ReplyError(method, ids, WhyNotSaved(ex));
                return;
            }
            if (ids.CorrelationId is not null) _sender.Reply(method, ids, new Dictionary<string, object?>());
        });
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
    private async Task HandleRestore(JsonElement p)
    {
        var ids = RequestIds.From(p);
        Dictionary<string, object?> payload;
        try
        {
            if (_failRestore && Interlocked.Decrement(ref _failuresRemaining) >= 0)
                throw new InvalidOperationException($"{FailRestoreEnvVar} is set");
            var local = await _layout.GetLayoutAsync(null).ConfigureAwait(false);
            var (hosts, unreachable, hostsHaveATab) = await ListHostsAsync(p).ConfigureAwait(false);
            // The window has a tab if ANY host has an attached desktop; only when none does is one
            // made, on this computer (IDesktopBackend.GetLayoutAsync).
            if (!hostsHaveATab && local.Desktops.All(d => d.DetachedAt is not null))
                local = await _layout.GetLayoutAsync(null, makeATabIfNone: true).ConfigureAwait(false);
            var active = _layout.SettleActive(local.Desktops.Concat(hosts.SelectMany(h => h.Snapshot.Desktops))
                .Where(d => d.DetachedAt is null).Select(d => d.Id).ToList());
            LayoutSnapshot Marked(LayoutSnapshot s) =>
                new(s.Desktops.Select(d => d with { IsActive = d.Id == active }).ToList(), active);
            payload = LayoutWire.ToRestoredPayload(Marked(local));
            payload["desktops"] = ((object[])payload["desktops"]!)
                .Concat(hosts.SelectMany(h => LayoutWire.ToRestoredPayloadFor(Marked(h.Snapshot), h.Host))).ToArray();
            if (p.TryGetProperty("hosts", out var hostsAsked) && hostsAsked.ValueKind == JsonValueKind.Array)
                payload["unreachableHosts"] = unreachable.ToArray();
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

    private async Task HandleList(JsonElement p)
    {
        var ids = RequestIds.From(p);
        var host = Str(p, "host");
        if (host is { Length: > 512 })
        {
            _sender.ReplyError("desktop:list", ids, "Invalid host");
            return;
        }
        // Connect on the rail is a listing the user pressed; every other listing is the window's own.
        if (UserOpen.SeenBy(p) is { } seen) _layout.OpenedByUser(host, null, seen);
        var payload = new Dictionary<string, object?> { ["host"] = host };
        try
        {
            var snapshot = await _layout.GetLayoutAsync(host).ConfigureAwait(false);
            // The host is back and still has changes of this window to make: the page does not draw a tab's terminals from
            // what is announced later, so what was read in between is read again behind them.
            if (_queues.Unfinished(host) is { } unfinished)
            {
                await Task.WhenAny(unfinished, Task.Delay(HostQueues.OthersWait, Time)).ConfigureAwait(false);
                snapshot = await _layout.GetLayoutAsync(host).ConfigureAwait(false);
            }
            payload["status"] = "ok";
            payload["desktops"] = LayoutWire.ToRestoredPayloadFor(snapshot, host ?? "").ToArray();
        }
        catch (DesktopHostException ex)
        {
            payload["status"] = ex.Unsupported ? "unsupported" : "unreachable";
            payload["desktops"] = Array.Empty<object>();
        }
        _sender.ReplyAs("desktop:listed", ids, payload);
    }

    /// <summary>
    /// The terminals a host's daemon has that no desktop shows, for the dock's Unplaced section. The
    /// daemon decides (<c>process.unplaced</c>); this relays the ids the window shows on screen.
    /// </summary>
    private async Task HandleUnplaced(JsonElement p)
    {
        var ids = RequestIds.From(p);
        var host = Str(p, "host");
        var placed = new List<string>();
        if (p.TryGetProperty("placed", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var el in arr.EnumerateArray())
                if (el.ValueKind == JsonValueKind.String && el.GetString() is { Length: > 0 and <= 128 } id) placed.Add(id);
        if (host is { Length: > 512 } || placed.Count > 4096)
        {
            _sender.ReplyError("process:unplaced", ids, "Invalid request");
            return;
        }
        var payload = new Dictionary<string, object?> { ["host"] = host };
        try
        {
            var result = await _layout.UnplacedAsync(host, placed).ConfigureAwait(false);
            payload["status"] = "ok";
            payload["processes"] = result.TryGetProperty("processes", out var rows) ? rows : default(JsonElement?);
            payload["daemonInstanceId"] = result.TryGetProperty("daemonInstanceId", out var inst) ? inst.GetString() : null;
        }
        catch (DesktopHostException ex)
        {
            payload["status"] = ex.Unsupported ? "unsupported" : "unreachable";
            payload["processes"] = Array.Empty<object>();
        }
        _sender.ReplyAs("process:unplaced:result", ids, payload);
    }

    // -- Desktop commands -----------------------------------------------------

    private Task HandleCreate(JsonElement p, long asked)
    {
        var name = Str(p, "name");
        var id = Str(p, "id");
        if (UserOpen.SeenBy(p) is { } seen) _layout.OpenedByUser(Str(p, "host"), null, seen);
        return _layout.CreateAsync(Str(p, "host"), name, id, asked);
    }

    private Task HandleDetach(JsonElement p)
    {
        var id = Str(p, "id");
        if (id is null) return Task.CompletedTask;
        // What was live and blocked in it as it closed. A malformed summary is dropped, never a
        // reason to refuse the close: the tab is already gone from the window, and the summary is
        // a label on the Closed-here row.
        var summary = DesktopCloseSummary.Parse(
            p.TryGetProperty("closeSummary", out var s) ? s : null, out var summaryError);
        if (summaryError is not null)
            DiagnosticLog.Log($"[LayoutHandler] desktop:close {id}: close summary dropped ({summaryError})");
        // replacementId/replacementName: the stand-in tab the GUI rendered when this was its last
        // one, so the backend's replacement is that desktop rather than a second, unknown one.
        return _layout.DetachAsync(id, Str(p, "replacementId"), Str(p, "replacementName"), summary);
    }

    /// <summary>Allowlisted <c>desktop:reattach:error</c> messages — both echo nothing but the outcome.</summary>
    internal const string ReattachUnknownDesktop = "Unknown desktop";
    internal const string ReattachAlreadyAttached = "Desktop is already attached";
    internal const string ReattachMissingId = "desktop:reattach requires an id";

    private async Task HandleReattach(JsonElement p, long asked)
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
        if (UserOpen.SeenBy(p) is { } seen) _layout.OpenedByUser(null, id, seen);
        DesktopOrigin.RequestId.Value = OriginOf(p) ?? ids.CorrelationId;
        ReattachResult result;
        try { result = await _layout.ReattachAsync(id, asked).ConfigureAwait(false); }
        catch (DesktopHostException)
        {
            _sender.ReplyError("desktop:reattach", ids, HostUnreachable);
            return;
        }
        if (!result.Reattached)
        {
            _sender.ReplyError("desktop:reattach", ids, result.Known ? ReattachAlreadyAttached : ReattachUnknownDesktop);
            return;
        }

        // The tab has to be rebuilt client-side — processes re-bootstrapped, attachments
        // re-verified, transcript restored — and nothing renders the desktop:layout broadcast,
        // so answer with this desktop in the restored shape, stamped with the request's ids.
        // See LayoutWire.ToReattachedPayload.
        _sender.ReplyAs("desktop:reattached", ids, LayoutWire.ToReattachedPayload(id, result.Snapshot ?? await _layout.GetLayoutAsync(null).ConfigureAwait(false)));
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
    /// <para>
    /// <c>forget: [recordId]</c> is what the window sends instead once the user has answered "Forget it
    /// anyway": only those records may be left behind, and everything else is still ended. <c>force</c> skipped
    /// every stop, so one unreachable terminal left the desktop's reachable ones running with nothing
    /// pointing at them. <c>seen: [recordId]</c> is what the user was shown; a desktop holding more than that
    /// is kept (<c>changed</c>) rather than ending work nobody was asked about.
    /// </para>
    /// <para>
    /// A refusal says what it was in fixed words: <c>code</c> (<see cref="ShutdownCode"/>) and, per record that
    /// could not be ended, its kind, its host's name and whether the host could not be reached.
    /// </para>
    /// </summary>
    private async Task HandleShutdownAsync(JsonElement p)
    {
        // Off the read thread: the layout reads and the stop below are SQLite and bridge I/O.
        await HandlerYield.OffReadThread();
        var ids = RequestIds.From(p);
        var id = Str(p, "id");
        if (id is null)
        {
            _sender.ReplyError("desktop:shutdown", ids, "Desktop shutdown requires an id");
            return;
        }
        // Without it every window on this backend takes the shutdown for its own act and keeps a tab whose desktop is gone.
        DesktopOrigin.RequestId.Value = OriginOf(p) ?? ids.CorrelationId;
        var refusal = await ShutdownAsync(id, HostHint(p), p.TryGetProperty("bindings", out var b) ? b : null,
            Bool(p, "force"), Ids(p, "forget") ?? [], Ids(p, "seen")).ConfigureAwait(false);
        if (refusal is null)
        {
            _sender.Reply("desktop:shutdown", ids, new Dictionary<string, object?> { ["id"] = id });
            return;
        }
        _sender.ReplyAs("desktop:shutdown:error", ids, new Dictionary<string, object?>
        {
            ["error"] = refusal.Error, ["code"] = refusal.Code, ["failures"] = refusal.Failures,
        });
    }

    /// <summary>
    /// The same shutdown, asked by the desktop's own daemon for a CLI or an agent on that host
    /// (<c>desktop.forwardRequested</c>). Nothing is ever forgotten this way: that is the user's answer.
    /// </summary>
    internal async Task<(bool Ok, string? Reason, object? Result)> ShutdownForwardedAsync(string id, string? host)
    {
        var refusal = await ShutdownAsync(id, host, null, force: false, forget: [], seen: null).ConfigureAwait(false);
        return refusal is null ? (true, null, null) : (false, refusal.Code switch
        {
            ShutdownCode.WorkRunning => "work-running",
            ShutdownCode.OwnerUnreachable => "unreachable",
            ShutdownCode.InProgress => "busy",
            _ => "refused",
        }, new { failures = refusal.Failures });
    }

    /// <summary>A shutdown that kept the desktop, in words that are safe to send.</summary>
    private sealed record ShutdownRefusal(string Error, string Code, object[] Failures);

    private static ShutdownRefusal Refuse(string error, string code, IEnumerable<object>? failures = null) =>
        new(error, code, failures?.ToArray() ?? []);

    /// <summary>Ends a desktop's work and forgets it; null when it is gone.</summary>
    private async Task<ShutdownRefusal?> ShutdownAsync(string id, string? host, JsonElement? bindingArray, bool force,
        HashSet<string> forget, HashSet<string>? seen)
    {
        lock (_shuttingDown)
        {
            if (!_shuttingDown.Add(id)) return Refuse("Desktop shutdown is already in progress", ShutdownCode.InProgress);
        }
        IReadOnlyList<DesktopWorkRecord> work = [];
        try
        {
            var desktop = await _layout.FindDesktopAsync(id, host).ConfigureAwait(false);
            if (desktop is null) return null;
            work = DesktopWorkFacts.Of(desktop);
            if (seen is not null && work.Any(w => !seen.Contains(w.Id)))
            {
                return Refuse(ShutdownChanged, ShutdownCode.Changed);
            }
            var bindings = new List<DesktopProcessBinding>();
            if (bindingArray is { } given)
            {
                if (given.ValueKind != JsonValueKind.Array)
                    throw new InvalidOperationException("Invalid desktop shutdown bindings");
                foreach (var binding in given.EnumerateArray())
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
                await _layout.ShutdownAsync(id, null, force: true).ConfigureAwait(false);
            }
            else
            {
                // The owner's daemon ends its own host's work (DesktopWorkStop). This window ends
                // only what that daemon cannot reach — records on other hosts, a live binding to
                // a legacy URI-keyed manager — and tells the daemon exactly
                // that (`stopped`), plus which records it routed to the daemon's own host
                // (`onOwnerHost`). The daemon is the one that decides to forget: it refuses while
                // anything it can see, or cannot place, is still running. A failure here throws
                // before the daemon is asked, so the desktop is kept.
                var owner = _layout.WorkOwnerOf(id);
                var outcome = DesktopStopOutcome.None;
                if (_stopDesktop is not null)
                    outcome = await _stopDesktop(desktop, bindings, owner, forget);
                else if (owner is null && (desktop.Processes.Count > 0 || desktop.Attachments?.Any(a =>
                    DesktopAttachmentKinds.IsSession(a.Kind)) == true))
                    throw new InvalidOperationException("Desktop shutdown service is unavailable");
                await _layout.ShutdownAsync(id, desktop, outcome.Stopped, onOwnerHost: outcome.OnOwnerHost, abandoned: forget)
                    .ConfigureAwait(false);
                await outcome.RetireAsync().ConfigureAwait(false);
            }
            return null;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[LayoutHandler] desktop:shutdown failed: {ex}");
            switch (ex)
            {
                case DesktopStopException stop:
                    return Refuse(ShutdownIncomplete, ShutdownCode.WorkRunning, stop.Faults.Select(f => new
                    {
                        id = f.Id,
                        kind = DesktopWorkFacts.KindOf(f.Kind),
                        host = DesktopWorkFacts.WireHost(f.Unreachable ?? work.FirstOrDefault(w => w.Id == f.Id)?.Host),
                        unreachable = f.Unreachable is not null,
                    }));
                // The owner's daemon refused: it names the records; what they are and where is this record's.
                case DesktopHostException { Reason: "work-running" } refused:
                    return Refuse(ShutdownIncomplete, ShutdownCode.WorkRunning, refused.FailedRecords.Select(f => new
                    {
                        id = f,
                        kind = work.FirstOrDefault(w => w.Id == f)?.Kind ?? DesktopWorkRecord.Terminal,
                        host = DesktopWorkFacts.WireHost(work.FirstOrDefault(w => w.Id == f)?.Host),
                        unreachable = false,
                    }));
                case DesktopHostException { Reason: "changed" }:
                    return Refuse(ShutdownChanged, ShutdownCode.Changed);
                case DesktopHostException { Refusal: null, Unsupported: false }:
                    return Refuse(HostUnreachable, ShutdownCode.OwnerUnreachable);
                default:
                    return Refuse(ShutdownIncomplete, ShutdownCode.Failed);
            }
        }
        finally
        {
            lock (_shuttingDown) _shuttingDown.Remove(id);
        }
    }

    /// <summary>Why a shutdown kept the desktop: a fixed vocabulary the window words its question and its row from.</summary>
    internal static class ShutdownCode
    {
        /// <summary>Records could not be ended; <c>failures</c> names them. The only one "Forget it anyway" answers.</summary>
        public const string WorkRunning = "work-running";
        /// <summary>The daemon that owns the desktop could not be asked, so neither it nor its record can go.</summary>
        public const string OwnerUnreachable = "owner-unreachable";
        public const string Changed = "changed";
        public const string InProgress = "in-progress";
        public const string Failed = "failed";
    }

    internal const string ShutdownIncomplete = "Could not stop all desktop work. The desktop was kept.";
    internal const string ShutdownChanged = "The desktop gained work since you were asked. It was kept.";

    /// <summary>
    /// What <c>desktop:shutdown</c> would end, read fresh from the desktop's owner: the question is asked
    /// with this, never with the window's last listing. Changes nothing, and connects to no host but the owner.
    /// </summary>
    private async Task HandleShutdownPreviewAsync(JsonElement p)
    {
        await HandlerYield.OffReadThread();
        var ids = RequestIds.From(p);
        var id = Str(p, "id");
        if (id is null)
        {
            _sender.ReplyError("desktop:shutdownPreview", ids, "Desktop shutdown requires an id");
            return;
        }
        DesktopSnapshot? desktop;
        try { desktop = await _layout.FindDesktopAsync(id, HostHint(p)).ConfigureAwait(false); }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[LayoutHandler] desktop:shutdownPreview failed: {ex}");
            _sender.ReplyError("desktop:shutdownPreview", ids, HostUnreachable);
            return;
        }
        _sender.Reply("desktop:shutdownPreview", ids, new Dictionary<string, object?>
        {
            ["id"] = id,
            // Its owner answered and has no such desktop: it is already gone.
            ["known"] = desktop is not null,
            ["detached"] = desktop?.DetachedAt is not null,
            ["work"] = desktop is null ? [] : DesktopWorkFacts.Of(desktop)
                .Select(w => new { id = w.Id, kind = w.Kind, host = DesktopWorkFacts.WireHost(w.Host) }).ToArray(),
            // Not work, but an open editor's unsaved text goes with the desktop, so it is never ended unasked.
            ["editors"] = desktop?.Attachments?.Count(a => a.Kind == DesktopAttachmentKinds.Editor) ?? 0,
        });
    }

    /// <summary>The host the window listed the desktop from, when it says.</summary>
    private static string? HostHint(JsonElement p) => Str(p, "host") is { Length: > 0 and <= 512 } h ? h : null;

    /// <summary>A bounded set of record ids, or null when the field is absent.</summary>
    private static HashSet<string>? Ids(JsonElement p, string name)
    {
        if (!p.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
        return arr.EnumerateArray().Take(4096).Where(e => e.ValueKind == JsonValueKind.String)
            .Select(e => e.GetString()!).Where(v => v.Length is > 0 and <= 256).ToHashSet(StringComparer.Ordinal);
    }

    private Task HandleRename(JsonElement p)
    {
        var id = Str(p, "id");
        var name = Str(p, "name");
        return id is not null && name is not null ? _layout.RenameAsync(id, name) : Task.CompletedTask;
    }

    private Task HandleSetHomeHost(JsonElement p)
    {
        var id = Str(p, "id");
        var key = Str(p, "homeHostKey");
        return id is not null && DesktopHomeHost.IsValidKey(key) ? _layout.SetHomeHostAsync(id, key!) : Task.CompletedTask;
    }

    private Task HandleReorder(JsonElement p)
    {
        var from = Int(p, "fromIndex");
        var to = Int(p, "toIndex");
        return from is not null && to is not null ? _layout.ReorderAsync(from.Value, to.Value) : Task.CompletedTask;
    }

    private Task HandleSetActive(JsonElement p, long asked)
    {
        var id = Str(p, "id");
        return id is not null ? _layout.SetActiveAsync(id, asked) : Task.CompletedTask;
    }

    // -- Process commands -----------------------------------------------------

    private Task HandleAddProcess(JsonElement p)
    {
        var desktopId = Str(p, "desktopId");
        if (desktopId is null || !p.TryGetProperty("process", out var procEl)) return Task.CompletedTask;
        return _layout.AddProcessAsync(desktopId, ParseProcess(procEl, desktopId));
    }

    private Task HandleRemoveProcess(JsonElement p)
    {
        var processId = Str(p, "processId");
        return processId is not null ? _layout.RemoveProcessAsync(processId) : Task.CompletedTask;
    }

    private Task HandleSetForeground(JsonElement p)
    {
        var desktopId = Str(p, "desktopId");
        var processId = Str(p, "processId");
        return desktopId is not null && processId is not null ? _layout.SetForegroundAsync(desktopId, processId) : Task.CompletedTask;
    }

    private Task HandleUpdateProcess(JsonElement p)
    {
        var processId = Str(p, "processId");
        if (processId is null) return Task.CompletedTask;
        return _layout.UpdateProcessAsync(processId, Str(p, "state"), Int(p, "pid"), Str(p, "cwd"),
            Str(p, "daemonProcessId"), Str(p, "daemonInstanceId"), Str(p, "sessionKey"), Str(p, "name"),
            Str(p, "command"), ProcessNameSources.Normalize(Str(p, "nameSource")),
            ProcessPlaces.Normalize(Str(p, "place")));
    }

    /// <summary>
    /// Records an attachment. <c>kind</c> is required and never inferred: a row whose kind was
    /// guessed is restored through the wrong path, which cannot find it and silently drops it.
    /// </summary>
    private Task HandleRecordAttachment(JsonElement p)
    {
        var desktopId = Str(p, "desktopId");
        var id = Str(p, "id");
        var kind = Str(p, "kind");
        if (desktopId is null || id is null || kind is null) return Task.CompletedTask;

        return _layout.RecordAttachmentAsync(
            desktopId,
            id,
            kind,
            Str(p, "command"),
            Str(p, "ownerProcessId"),
            Str(p, "sourceKind"),
            Str(p, "sourceUri"),
            Str(p, "daemonInstanceId"),
            // Stored verbatim — the layout does not interpret a kind's own fields (see
            // LayoutService.RecordAttachment) — except that an HTTP request panel's definition loses
            // its typed credentials first (HttpCredentials, the rule the daemon's layout also applies).
            BeagleTerm.Capabilities.HttpCredentials.ForPersistedPanelPayload(RawObject(p, "payload")));
    }

    private Task HandleForgetAttachment(JsonElement p)
    {
        var id = Str(p, "id");
        return id is not null ? _layout.ForgetAttachmentAsync(id, continued: Str(p, "reason") == "continued") : Task.CompletedTask;
    }

    // -- Other hosts ------------------------------------------------------------

    /// <summary>Allowlisted text for a host whose desktops could not be listed.</summary>
    internal const string HostUnreachable = "That host could not be reached";

    /// <summary>
    /// The desktops of other hosts a restore adds, by <c>host</c>: every
    /// host the request names (<c>hosts</c>, connection URIs) and every host this backend holds a live
    /// bridge to (<see cref="IDesktopBackend.ConnectedHosts"/>). The page's own boot names none — it cannot
    /// know which hosts own its tabs before it has them — so without the second half a reload dropped the
    /// tab of every desktop an SSH or WSL daemon owns. A host that cannot be asked is reported in
    /// <c>unreachableHosts</c> and its desktops are simply absent — never deleted, and never a reason to
    /// fail the restore of this computer's own. A desktop two spellings of one host both list is sent once.
    /// </summary>
    private async Task<(List<(string Host, LayoutSnapshot Snapshot)> Hosts, List<object> Unreachable, bool AnyAttached)> ListHostsAsync(JsonElement p)
    {
        var found = new List<(string Host, LayoutSnapshot Snapshot)>();
        var unreachable = new List<object>();
        var anyAttached = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var asked = new List<string>();
        void Ask(string? host)
        {
            // This computer is listed already.
            if (asked.Count >= MaxHosts || string.IsNullOrWhiteSpace(host) || host.Length > 512
                || host.Equals("local", StringComparison.OrdinalIgnoreCase) || !seen.Add(host)) return;
            asked.Add(host);
        }
        if (p.TryGetProperty("hosts", out var hosts) && hosts.ValueKind == JsonValueKind.Array)
            foreach (var h in hosts.EnumerateArray().Take(MaxHosts))
                Ask(h.ValueKind == JsonValueKind.String ? h.GetString() : null);
        foreach (var host in _layout.ConnectedHosts) Ask(host);

        // Every host at once. Each listing has its own budget (DaemonDesktopBackend's list budget), and they used
        // to run one after another, so a host that could not answer — a hung WSL, an SSH host behind a dead VPN —
        // held up every host listed after it, and the window's restore with them.
        var listings = await Task.WhenAll(asked.Select(async host =>
        {
            try { return (host, snapshot: (LayoutSnapshot?)await _layout.GetLayoutAsync(host).ConfigureAwait(false), error: (DesktopHostException?)null); }
            catch (DesktopHostException ex) { return (host, snapshot: (LayoutSnapshot?)null, error: ex); }
        })).ConfigureAwait(false);
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (host, snapshot, error) in listings)
        {
            if (snapshot is not null)
            {
                var fresh = snapshot with { Desktops = snapshot.Desktops.Where(d => listed.Add(d.Id)).ToList() };
                found.Add((host, fresh));
                anyAttached |= fresh.Desktops.Any(d => d.DetachedAt is null);
            }
            else
            {
                unreachable.Add(new { host, reason = error!.Unsupported ? "unsupported" : "unreachable" });
            }
        }
        return (found, unreachable, anyAttached);
    }

    internal const int MaxHosts = 16;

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
        Waiting = StrArray(el, "waiting"),
        NameSource = ProcessNameSources.Normalize(Str(el, "nameSource")),
        Place = ProcessPlaces.Normalize(Str(el, "place")),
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

    /// <summary>A bounded, printable origin id, or null: it is echoed to every window.</summary>
    private static string? OriginOf(JsonElement p) =>
        Str(p, "originRequestId") is { Length: > 0 and <= 128 } o && !o.Any(char.IsControl) ? o : null;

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

/// <summary>The calls about layout files (docs/features/desktop-layouts.md), relayed to the owning daemon as the console's are.</summary>
internal static class LayoutFileOps
{
    public static readonly string[] All = ["layouts", "saveLayout", "openLayout", "startWaiting"];
}
