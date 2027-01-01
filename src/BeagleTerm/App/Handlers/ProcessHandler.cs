using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Mosh;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Pty.Transport.Mosh;
using BeagleTerm.Services.Diagnostics;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Routes process:* frontend messages through the session bridge to the SessionServer.
/// Each process:* message maps to the corresponding process.* JSON-RPC method on the server.
/// Notifications from the server (process.output, process.exited) are forwarded back
/// to the frontend as process:output, process:exited.
///
/// <para>
/// Routing, bridge acquisition and fault handling are <see cref="BridgeRequestPipeline"/>'s;
/// every failure goes out through the request's <see cref="ReplyScope"/>. What is left here is
/// what each process RPC means — including the two answers a caller may treat as PROOF, both
/// read from the daemon's structured refusal data, never from its message text
/// (<see cref="BridgeRefusals"/>).
/// </para>
/// </summary>
internal sealed class ProcessHandler : IMessageHandler, IDisposable
{
    private const string ErrorType = "process:error";

    private readonly MessageSender _sender;
    private readonly SessionTransportRegistry _registry;
    private readonly BridgeRequestPipeline _pipeline;
    private readonly BridgeNotificationRouter _notificationRouter;

    /// <summary>How this backend declares itself a window to a session server (local, or the web host's remote).</summary>
    public WindowDeclaration Window { get; init; } = WindowDeclaration.Local;

    /// <summary>Where a spawn refused by a draining daemon is held until its host's replace flow moves on.</summary>
    public ReplaceFlows Flows { get; init; } = ReplaceFlows.Default;

    /// <summary>Where the user allowed the helper of a remote terminal to be compiled.</summary>
    internal RemoteCompileConsent Compile { get; init; } = RemoteCompileConsent.ForThisUser();

    /// <summary>
    /// Records a terminal on a desktop (<see cref="IDesktopBackend.RecordAttachmentAsync"/>): how a held spawn that
    /// continued on the new server is kept in place when the page that asked for it is gone — the next restore renders it.
    /// Wired by the router once the desktop backend exists; null in tests that do not ask.
    /// </summary>
    internal Func<string, string, string, string?, string?, string?, string?, string?, string?, Task>? RecordAttachment { get; set; }

    /// <summary>
    /// How long Continue waits for a held spawn's session to come back on the new server (its page reconnects the shell
    /// it was typed in, under the same session key) before falling back to the block's own recovery.
    /// </summary>
    internal TimeSpan SuccessorWait { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>The poll Continue waits with (a seam for tests).</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = (d, ct) => Task.Delay(d, ct);

    public ProcessHandler(
        MessageSender sender,
        ISessionBridgeManager localBridgeManager,
        SessionTransportRegistry registry,
        ITransportResolver? transportResolver = null)
    {
        _sender = sender;
        _registry = registry;
        _notificationRouter = new BridgeNotificationRouter(sender, new Dictionary<string, string>
        {
            ["process.output"] = "process:output",
            ["process.exited"] = "process:exited",
            // How far a window's numbered keys have been shown by the program, sent ahead of the output that shows them.
            ["process.typed"] = "process:typed",
            // An agent terminal waiting in tman's queue for an agent slot before its program starts
            // (docs/features/fleet-allocation.md); carries the spawn's correlationId and the program name only.
            ["process.slotWaiting"] = "process:slotWaiting",
            // The daemon's classification of an ordinary terminal (needs-input / working / idle), pushed
            // when it changes. Absent from older daemons; the frontend reads absence as "unknown".
            ["process.activity"] = "process:activity",
            // Which working terminals' activity is flowing now (ActivityFlow): the changes since the daemon's last tick,
            // {flowing: [ids], stopped: [ids]}. The working ring turns for these and holds still for the rest.
            ["process.flow"] = "process:flow",
            // The agents an answer to costs a whole re-read of their context (docs/features/prompt-cache-warning.md): all of the host's, on change.
            ["process.promptCache"] = "process:promptCache",
            // A program's own notification (OSC 9 / 777, or process.reportActivity {notify}); one-shot.
            ["process.notify"] = "process:notify",
            // A program on the host asked to open a web page (bctl as $BROWSER → process.openUrl).
            // Carries the terminal's session manager so the window can forward a localhost port first.
            ["process.urlRequested"] = "process:urlRequested",
            // The daemon telling THIS bridge that another client took a process it held. This is
            // the only way a client learns it was displaced — the GUI has no detach command of
            // its own (process:detach was a dead message and is gone); a disconnect detaches.
            ["process.displaced"] = "process:displaced",
            // Ctrl+Z stopped the program under its job-control parent (Linux/SSH/WSL), or it was
            // continued. Re-sent to a new owner while suspended, so a reload still shows it docked.
            ["process.suspended"] = "process:suspended",
            // Terminals a crashed daemon left that did not answer the next one at first: it holds them now, and the
            // panes showing them attach again without being asked to.
            ["process.recovered"] = "process:recovered",
            ["process.resumed"] = "process:resumed",
            // The fake tmux (pane.*): a program in one of this window's terminals opened, replaced,
            // closed or titled a pane, and the window shows it as a tile beside the leader.
            ["process.paneOpened"] = "process:paneOpened",
            ["process.paneRespawned"] = "process:paneRespawned",
            ["process.paneClosed"] = "process:paneClosed",
            ["process.paneTitled"] = "process:paneTitled",
            // ...and laid panes out (select-layout, select-pane, resize-pane, swap-pane, join-pane), or
            // opened a tmux window — a desktop the host made (new-window, break-pane).
            ["process.paneLayout"] = "process:paneLayout",
            ["process.windowOpened"] = "process:windowOpened",
            // Process messaging (msg.send): a message reached a process this window holds — queued in its
            // mailbox or typed into its terminal. The frontend records it for the tile; nothing to answer.
            ["process.message"] = "process:message",
            // B11: a /claude turn began, ended, or became uncertain — the daemon's whole turn state,
            // plus the ring sequence of the output that held the turn's result line (outputSeq).
            ["process.turn"] = "process:turn",
            // A /claude chat's prompt queue changed (design §6.1): the queue as it stands, and the prompt the daemon
            // just handed to Claude (`sent`), which the window shows as the user's message.
            ["process.queue"] = "process:queue",
            // A /claude chat handed over to a terminal or came back (design §4.5, D8): the daemon's handover state,
            // including whether Back to chat may run now (`canReturn`).
            ["process.handover"] = "process:handover",
            // A finished thread whose CLI the daemon stopped, or started again (chat-threads.md §4.3).
            ["process.rest"] = "process:rest",
            // Where a /claude chat works changed (a turn's end, a git state that moved): §6.3.
            ["process.placeChanged"] = "process:placeChanged",
        }, registry: registry);
        _pipeline = new BridgeRequestPipeline(
            new SessionManagerBridgeResolver(localBridgeManager, transportResolver, registry),
            (bridge, sessionManagerId) => _notificationRouter.WireIfNeeded(bridge, sessionManagerId),
            nameof(ProcessHandler));
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("process:spawn", HandleProcessSpawnAsync);
        register("process:allow-remote-compile", HandleAllowRemoteCompileAsync);
        register("process:input", HandleProcessInputAsync);
        register("process:take-unread", HandleTakeUnreadAsync);
        register("process:run-command", HandleRunCommandAsync);
        register("process:typing", HandleTypingAsync);
        register("process:resize", HandleProcessResizeAsync);
        register("process:ack-output", HandleAckOutputAsync);
        register("process:kill", HandleProcessKillAsync);
        register("process:background", HandleProcessBackgroundAsync);
        register("process:foreground", HandleProcessForegroundAsync);
        register("process:resume", HandleProcessResumeAsync);
        // process:detach and process:list are gone: no frontend sent either
        // (.claude/rules/message-naming.md, dead messages). A client disconnect is what detaches,
        // and the process inventory comes from sm:list-processes. The daemon-side process.detach /
        // process.list RPCs are untouched — this removes the GUI relay, not the capability.
        register("process:attach", HandleProcessAttachAsync);
        register("process:transcript", HandleProcessTranscriptAsync);
        // The one Copilot message left: a recorded Copilot SDK chat read back, read-only (LegacyCopilotTranscripts).
        register("copilot:transcript", HandleCopilotTranscriptAsync);
        register("process:preview", HandleProcessPreviewAsync);
        register("process:describe-work", HandleDescribeWorkAsync);
        register("process:resolve-path", HandleResolvePathAsync);
        register("process:settle-outcome", HandleSettleOutcomeAsync);
        register("process:open-url", HandleOpenUrlAsync);
        register("process:set-attention", HandleSetAttentionAsync);
        register("process:spawnInProject", HandleSpawnInProjectAsync);
        register("shell:list", HandleShellListAsync);
        register("process:look", HandleLookAsync);
        register("process:report-waits", HandleReportWaitsAsync);
        register("process:listActivity", HandleListActivityAsync);
        register("process:promptCaches", p => RelayPromptCacheAsync("process:promptCaches", "process.promptCaches", p, []));
        register("process:setPromptCacheWarning", p => RelayPromptCacheAsync("process:setPromptCacheWarning", "process.setPromptCacheWarning", p,
            Window.Into(new Dictionary<string, object?> { ["tokens"] = p.TryGetProperty("tokens", out var tokens) && tokens.TryGetInt32(out var n) ? n : null })));
        register("process:messages", HandleMessagesAsync);
        register("process:press-badge", HandlePressBadgeAsync);
        register("process:queue", HandleQueueAsync);
        register("process:thread-diff", HandleThreadDiffAsync);
        register("process:thread-hint", HandleThreadHintAsync);
        register("process:handover", HandleHandoverAsync);
        register("claudeconv:list", HandleClaudeConversationsAsync);
        register("claudeconv:preview", p => HandleClaudeConversationAsync(p, "claudeconv:preview", ClaudeConversationMethods.Preview,
            "This host cannot show a conversation before it is opened yet", "The conversation could not be read."));
        register("claudeconv:rename", p => HandleClaudeConversationAsync(p, "claudeconv:rename", ClaudeConversationMethods.Rename,
            "This host cannot rename its Claude conversations yet", "The conversation could not be renamed."));
        register("process:claude-resume", HandleClaudeResumeAsync);
        register("process:place", HandlePlaceAsync);
    }

    /// <summary>
    /// The session manager a <c>process:*</c> request addresses: the one it names, else the
    /// (always local) default. Read through <see cref="RequestIds"/>, so a JSON <c>null</c> or a
    /// blank id is "none named", exactly as an absent field is.
    /// </summary>
    private string? SessionManagerIdOf(RequestIds ids) => ids.SessionManagerId ?? _registry.DefaultSessionManagerId;

    /// <summary>
    /// The scope a <c>process:*</c> failure goes out on. Only the request's correlation id is
    /// echoed, plus <paramref name="attachProcessId"/> for <c>process:attach</c>, whose caller
    /// matches its failure on it. Never the process for anything else: a chat treats a
    /// <c>process:error</c> naming its attach target as "the reattach failed" and forgets the
    /// desktop linkage — a dropped keystroke must never do that.
    /// </summary>
    private ReplyScope Scope(RequestIds ids, string? sessionManagerId, string? attachProcessId = null)
        => ReplyScope.On(_sender, ErrorType, new RequestIds(ids.CorrelationId, null, null, null, null, attachProcessId))
            .WithErrorContext("sessionManagerId", sessionManagerId);

    /// <summary>What a request about a process whose daemon was replaced is told (allowlisted, fixed text).</summary>
    internal const string DaemonReplacedMessage =
        "The session server that ran this terminal was replaced; the terminal is no longer running";

    private static string? ProcessIdOf(JsonElement payload)
        => payload.TryGetProperty("processId", out var el) && el.ValueKind == JsonValueKind.String
            && el.GetString() is { Length: > 0 } id ? id : null;

    private static int? IntOf(JsonElement payload, string name)
        => payload.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number ? el.GetInt32() : null;

    /// <summary>
    /// Carries the window's cell size (<c>cellWidth</c> / <c>cellHeight</c>, CSS pixels) to the
    /// daemon when the page sent both as numbers. Only relayed: the daemon validates it and decides
    /// what it means (<c>CellPixelSize</c> — the PTY's pixel size and the screen's image measure).
    /// </summary>
    internal static void AddCellSize(JsonElement payload, Dictionary<string, object?> rpcParams)
    {
        if (payload.TryGetProperty("cellWidth", out var w) && w.ValueKind == JsonValueKind.Number
            && payload.TryGetProperty("cellHeight", out var h) && h.ValueKind == JsonValueKind.Number
            && w.TryGetDouble(out var width) && h.TryGetDouble(out var height)
            && double.IsFinite(width) && double.IsFinite(height))
        {
            rpcParams["cellWidth"] = width;
            rpcParams["cellHeight"] = height;
        }
    }

    /// <summary>
    /// The bridge for a keystroke or resize: the CONNECTED one, never a new connect. While a host
    /// is down, a get-or-create made every queued keystroke run a full bootstrap (up to the
    /// transport's connect deadline, 180s on WSL) one after another — the reconnect loop owns
    /// bringing the bridge back, and input typed into a dead terminal has nowhere meaningful to
    /// go. Returns null (after reporting it) when there is no live bridge. A manager that cannot
    /// answer the question (test doubles) keeps the get-or-create path.
    /// </summary>
    private async Task<ISessionBridge?> GetConnectedBridgeForInputAsync(string? sessionManagerId, string? processId,
        ReplyScope scope)
    {
        // A NAMED manager this backend does not know is refused, never defaulted: falling through
        // to the local bridge would deliver a remote chat's prompt or permission answer to the
        // wrong daemon (a stale id after a backend restart looks exactly like this).
        var route = _pipeline.RouteFor(sessionManagerId);
        if (route.RetiredWithDaemon is not null)
        {
            // Not "unknown": this backend retired the id when its daemon was replaced, so the process
            // is gone with that daemon. Said with the restore vocabulary's code so the terminal turns
            // into a tombstone with Restart instead of a pane that swallows every key.
            DiagnosticLog.Log($"[ProcessHandler] refused input/resize for {processId}: its daemon was replaced ({sessionManagerId})");
            scope.Error(DaemonReplacedMessage, BridgeRefusals.DaemonRestartedCode);
            return null;
        }
        if (!route.IsKnown)
        {
            DiagnosticLog.Log($"[ProcessHandler] refused input/resize for {processId}: unknown session manager {sessionManagerId}");
            scope.Error("Unknown session server; input was not delivered", "unknown-session-manager");
            return null;
        }

        if (!route.Manager.CanReportConnectedBridge)
            return await _pipeline.AcquireAsync(sessionManagerId, scope);

        var bridge = route.Manager.TryGetConnectedBridge(route.Config);
        if (bridge is null)
        {
            // Not stamped with processId (see Scope). The connection state itself reaches the UI
            // through sm:state-changed.
            DiagnosticLog.Log($"[ProcessHandler] dropped input/resize for {processId}: no live bridge for {sessionManagerId ?? "local"}");
            scope.Error("Not connected to the session server; input was not delivered", "not-connected");
            return null;
        }

        WireIfNeeded(bridge, route.WireId(sessionManagerId));
        return bridge;
    }

    private async Task HandleProcessSpawnAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        var scope = Scope(ids, sessionManagerId);

        var command = payload.TryGetProperty("command", out var cmdEl) ? cmdEl.GetString() : null;
        var cols = IntOf(payload, "cols") ?? 80;
        var rows = IntOf(payload, "rows") ?? 24;

        if (BeagleTrace.IsEnabled(BeagleTrace.Category.Routing))
        {
            BeagleTrace.Emit(BeagleTrace.Category.Routing, "process_spawn", new
            {
                sessionId = sessionManagerId,
                correlationId = ids.CorrelationId,
                commandLength = command?.Length ?? 0,
                cols,
                rows,
            });
        }

        // A chat the user opened on a host they had disconnected: the spawn's own connect is refused without this.
        if (_pipeline.RouteFor(sessionManagerId) is { IsKnown: true } openedOn)
            UserOpen.Tell(payload, openedOn.Manager, openedOn.Config.ConnectionKey);

        var rpcParams = new Dictionary<string, object?>
        {
            ["command"] = command,
            ["cols"] = cols,
            ["rows"] = rows
        };
        if (sessionManagerId is not null) rpcParams["sessionManagerId"] = sessionManagerId;
        AddCellSize(payload, rpcParams);

        // usePty must survive this hop. The frontend sends it and the daemon reads it, but this
        // proxy silently dropped it, so the daemon's default (true) always won and /claude —
        // which asks for PIPES — still ran under a pseudoconsole. Under one, its "\n"-terminated
        // JSONL input sits in the line discipline undelivered (a PTY completes lines on CR), so
        // the CLI never saw a message and every chat hung on "Waiting for response...".
        if (payload.TryGetProperty("usePty", out var ptyEl)
            && ptyEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            rpcParams["usePty"] = ptyEl.ValueKind == JsonValueKind.True;
        }

        // The daemon validates it (an existing absolute directory) and refuses otherwise; this hop only carries it.
        if (payload.TryGetProperty("cwd", out var cwdEl) && cwdEl.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(cwdEl.GetString()))
        {
            rpcParams["cwd"] = cwdEl.GetString()!;
        }

        if (payload.TryGetProperty("args", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
        {
            rpcParams["args"] = argsEl.EnumerateArray()
                .Where(a => a.ValueKind == JsonValueKind.String)
                .Select(a => a.GetString()!)
                .ToArray();
        }

        // Facts for the daemon's fleet decision: which request this is (process:slotWaiting names it) and
        // who started it — a launcher's run is queued under tman, a command the user typed never is.
        if (ids.CorrelationId is { } spawnCorrelation) rpcParams["correlationId"] = spawnCorrelation;
        if (JsonPayload.String(payload, "launch") is { } launch && launch is "template" or "rerun" or "operation") rpcParams["launch"] = launch;
        if (JsonPayload.String(payload, "kind") is { Length: > 0 and <= 32 } kind) rpcParams["kind"] = kind;
        // Declared long-lived (a watcher, a local server): the daemon books it as a service (LaunchBooking).
        if (payload.TryGetProperty("longLived", out var longLived) && longLived.ValueKind == JsonValueKind.True) rpcParams["longLived"] = true;
        // Meant to keep running (a server started from Serve): run again by itself after the session server stopped it. The
        // daemon decides (ComesBack); this hop only carries it.
        if (payload.TryGetProperty("rerun", out var rerun) && rerun.ValueKind == JsonValueKind.True) rpcParams["rerun"] = true;
        // The page's word that the user clicked this launch (a template, a rerun): it starts without waiting for an agent
        // slot (SpawnAdmission). The page sets it on a click only; this hop only carries it.
        if (payload.TryGetProperty("byUser", out var byUser) && byUser.ValueKind == JsonValueKind.True) rpcParams["byUser"] = true;
        // "Start again" after an agent-slot wait ended: the daemon runs the request IT kept under this id
        // (docs/features/fleet-allocation.md); command, args and cwd above are the block's labels only.
        if (JsonPayload.String(payload, "respawnOf") is { Length: > 0 and <= 64 } respawnOf) rpcParams["respawnOf"] = respawnOf;
        // A restart of a terminal a stop or replace cut off: the daemon takes its ledger record and decides whether to
        // type the continuation once the agent is back at its prompt (ShutdownLedger). This hop only carries it.
        if (JsonPayload.String(payload, "continueOf") is { Length: > 0 and <= 64 } continueOf)
        {
            rpcParams["continueOf"] = continueOf;
            Window.Into(rpcParams); // only a window may go on as a cut-off terminal under another command
        }
        // The tile this starts, and the process it takes the place of: the daemon starts a tile's command once, whichever
        // window asks (TileStarts). This hop only carries it.
        if (JsonPayload.String(payload, "startOf") is { Length: > 0 and <= 128 } startOf) rpcParams["startOf"] = startOf;
        if (JsonPayload.String(payload, "replaces") is { Length: > 0 and <= 64 } replaces) rpcParams["replaces"] = replaces;
        // A split or new pane opened from a terminal: the daemon starts it where that terminal is now (WorkCwd), which
        // only the daemon can see. This hop only carries it.
        if (JsonPayload.String(payload, "cwdOf") is { Length: > 0 and <= 64 } cwdOf) rpcParams["cwdOf"] = cwdOf;
        // A restart of a recovered /claude chat takes over that chat's prompt queue; the daemon decides whether it
        // drains (its --resume proven) or pauses. This hop only carries it.
        if (JsonPayload.String(payload, "adoptQueueOf") is { Length: > 0 and <= 64 } adoptQueueOf) rpcParams["adoptQueueOf"] = adoptQueueOf;
        // A /claude chat's thread: the chat and the waiting message it is for. The daemon decides the folder and hands the
        // message over (docs/design/chat-threads.md). This hop only carries them.
        if (JsonPayload.String(payload, "threadOf") is { Length: > 0 and <= 64 } threadOf) rpcParams["threadOf"] = threadOf;
        if (JsonPayload.String(payload, "threadItem") is { Length: > 0 and <= 64 } threadItem) rpcParams["threadItem"] = threadItem;
        // The user's auto-continue setting, a fact: false keeps the daemon from continuing what it restarts.
        if (payload.TryGetProperty("autoContinue", out var autoContinue) && autoContinue.ValueKind == JsonValueKind.False)
            rpcParams["autoContinue"] = false;

        // A PowerShell remoting session's terminal runs on its computer, whoever asks: a typed line, a new tile, a restart. What
        // only means something on this one is left out: a neighbour's folder (it starts where the session is) and the launch kind.
        // A program without a terminal (a /claude chat) has no place there: the session refuses it in its own words.
        if (RemoteComputerOf(sessionManagerId) is { } computer && rpcParams.GetValueOrDefault("usePty") is not false)
        {
            rpcParams["remote"] = new Dictionary<string, object?> { ["mayCompile"] = Compile.Has(computer.ComputerLabel) };
            rpcParams.Remove("cwdOf");
            rpcParams.Remove("launch");
        }

        // A Mosh session has terminals on its host and nothing else, whatever is asked for.
        var mosh = _pipeline.RouteFor(sessionManagerId) is { IsKnown: true, Config: MoshTransportConfig overMosh } ? overMosh : null;
        if (mosh is not null)
        {
            rpcParams["remote"] = new Dictionary<string, object?>();
            rpcParams.Remove("cwdOf");
            rpcParams.Remove("launch");
        }

        var placement = PlacementOf(payload);
        // The console an inline terminal is for: the daemon ends it with that one's desktop, also before the window has recorded it there.
        if (placement is not null) rpcParams["ownerProcessId"] = placement.OwnerProcessId;
        var continued = new DrainContinuation();
        var reply = await SpawnHoldingForDrainAsync(sessionManagerId, rpcParams, scope, ids.CorrelationId, command, placement, continued);
        if (mosh is not null && !reply.Answered && reply.Refusal?.Code == JsonRpcProtocol.MoshStartRequired)
        {
            try
            {
                using var start = await StartMosh(mosh, MoshStarter.LineOf(command, rpcParams.GetValueOrDefault("args") as string[], rpcParams.GetValueOrDefault("cwd") as string),
                    null, GuiRequestCancellation.Token);
                rpcParams["remote"] = new Dictionary<string, object?> { [MoshStart.Param] = start.ToParams() };
                reply = await SpawnHoldingForDrainAsync(sessionManagerId, rpcParams, scope, ids.CorrelationId, command, placement, continued);
            }
            catch (Exception ex) when (ex is ConnectionFailedException or OperationCanceledException)
            {
                DiagnosticLog.Log($"[ProcessHandler] mosh start failed: {(ex as ConnectionFailedException)?.Detail ?? ex.GetType().Name}");
                scope.Error(ex is ConnectionFailedException ? ErrorSanitizer.ForClient(ex) : $"Opening a terminal on {mosh.HostLabel} was cancelled");
                return;
            }
            finally { rpcParams["remote"] = new Dictionary<string, object?>(); } // the key goes with the one request
        }
        if (reply.Answered) return;

        if (reply.IsRefused)
        {
            // A daemon that no longer knows the manager (it restarted under this page) is the one
            // refusal the spawner recovers from by itself, exactly as sm:exec's: rebind the owning
            // process and resend — nothing was started.
            var code = BridgeRefusals.IsSessionManagerGone(reply.Refusal) ? BridgeRefusals.SessionManagerGoneCode
                // The user cancelled its wait for an agent slot: nothing started, and the block says so —
                // with the id the daemon kept the request under, for its "Start again".
                : BridgeRefusals.SpawnRefusalCode(reply.Refusal);
            scope.Error(reply.Refusal!.Message ?? "process.spawn failed", code,
                code == BridgeRefusals.SlotCancelledCode
                    ? Fields(("respawnId", BridgeRefusals.DataString(reply.Refusal, "respawnId")),
                        ("why", BridgeRefusals.DataString(reply.Refusal, "why")))
                    : null);
            return;
        }

        if (!reply.TryGetResult(out var result))
        {
            // A result-less success used to send NOTHING, and the spawning tile sat blank until
            // its silence deadline.
            scope.Error(BridgeRefusals.NoResult("process.spawn"));
            return;
        }

        var spawned = MessageSenderReplyExtensions.Flatten(result);
        // TryAdd: the daemon's reply does not name the manager, and an indexer read of a missing key throws.
        if (continued.OnSessionManager is { } successor) spawned.TryAdd("sessionManagerId", successor);
        scope.ResultAs("process:spawned", spawned);
        if (continued.OnSessionManager is not null) await AnnounceContinuedAsync(continued, spawned, command, rpcParams, placement, ids.CorrelationId);
    }

    /// <summary>Starts a mosh-server on a host. A test names its own.</summary>
    internal Func<MoshTransportConfig, string?, IProgress<ConnectionProgress>?, CancellationToken, Task<MoshStart>> StartMosh { get; set; } = MoshStarter.StartAsync;

    private PsRemoteTransportConfig? RemoteComputerOf(string? sessionManagerId) =>
        _pipeline.RouteFor(sessionManagerId) is { IsKnown: true, Config: PsRemoteTransportConfig there } ? there : null;

    /// <summary>
    /// The user's yes to the question a refused spawn asked (<see cref="BridgeRefusals.RemoteCompileCode"/>), for the computer of that
    /// session. The window then asks for the terminal again.
    /// </summary>
    private async Task HandleAllowRemoteCompileAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var scope = ReplyScope.ForMethod(_sender, "process:allow-remote-compile", ids);
        if (RemoteComputerOf(SessionManagerIdOf(ids)) is not { } computer)
        {
            scope.Error("This tab is not connected to the other computer any more. Connect it and try again.");
            return;
        }
        try
        {
            await Compile.AllowAsync(computer.ComputerLabel);
            scope.Result();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Log($"[ProcessHandler] could not save the answer for a remote computer: {ex.GetType().Name}");
            scope.Error("Your answer could not be saved, so nothing was started. Is the disk full?");
        }
    }

    /// <summary>What a held spawn's Continue found: the session manager on the new server it started under.</summary>
    private sealed class DrainContinuation
    {
        public string? OnSessionManager;
        public string? ConnectionKey;
    }

    /// <summary>The page's word for where its block lives (<c>placement</c>: desktop, owning process, block), bounded.</summary>
    internal static HeldPlacement? PlacementOf(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("placement", out var p) || p.ValueKind != JsonValueKind.Object)
            return null;
        var desktop = JsonPayload.String(p, "desktopId");
        var owner = JsonPayload.String(p, "ownerProcessId");
        var execution = JsonPayload.String(p, "executionId");
        if (desktop is not { Length: > 0 and <= 128 } || owner is not { Length: > 0 and <= 128 }) return null;
        return new HeldPlacement(desktop, owner, execution is { Length: > 0 and <= 128 } ? execution : null);
    }

    /// <summary>
    /// A held spawn started on the new server: it is recorded on its desktop (so a page that reloaded meanwhile — or
    /// reloads later — renders it like any restored terminal), and every page is told <c>process:drainContinued</c>, so
    /// one that no longer has the block renders it in place now; the page that still has it already bound it from
    /// <c>process:spawned</c>.
    /// </summary>
    private async Task AnnounceContinuedAsync(DrainContinuation continued, Dictionary<string, object?> spawned, string? command,
        Dictionary<string, object?> rpcParams, HeldPlacement? placement, string? correlationId)
    {
        if (placement is null) return;
        var processId = spawned.TryGetValue("processId", out var pid) ? pid?.ToString() : null;
        if (string.IsNullOrEmpty(processId)) return;
        var cwd = rpcParams.TryGetValue("cwd", out var c) ? c as string : null;
        var args = rpcParams.TryGetValue("args", out var a) ? a as string[] : null;
        var argv = command is { Length: > 0 } ? new[] { command }.Concat(args ?? []).ToArray() : null;
        if (RecordAttachment is { } record)
        {
            try
            {
                var payloadJson = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["cwd"] = cwd,
                    ["argv"] = argv,
                }.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value));
                await record(placement.DesktopId, processId, "pty", command ?? "", placement.OwnerProcessId, null, null,
                    spawned.TryGetValue("daemonInstanceId", out var d) ? d?.ToString() : null, payloadJson).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The terminal runs either way; a page that is open renders it from the message below.
                DiagnosticLog.Log($"[ProcessHandler] continued spawn {processId}: could not record it on desktop {placement.DesktopId}: {ex.Message}");
            }
        }
        _sender.Send("process:drainContinued", new Dictionary<string, object?>
        {
            ["correlationId"] = correlationId,
            ["processId"] = processId,
            ["sessionManagerId"] = continued.OnSessionManager,
            ["connectionKey"] = continued.ConnectionKey,
            ["desktopId"] = placement.DesktopId,
            ["ownerProcessId"] = placement.OwnerProcessId,
            ["executionId"] = placement.ExecutionId,
            ["command"] = command,
            ["args"] = args,
            ["cwd"] = cwd,
        });
    }


    /// <summary>
    /// Routes and sends one <c>process.spawn</c> — holding it while its host DRAINS for a server replace.
    ///
    /// <para>
    /// A daemon draining for an until-idle replace refuses new work with a structured <c>draining</c> refusal
    /// (<c>DrainPolicy</c>). That is not a failure to the user: the request is held in <see cref="ReplaceFlows"/>
    /// (the window is told <c>process:drainHeld</c>, and its block shows it waiting for the update) and sent again when the
    /// flow moves on. Sending again goes back through the ROUTE, not the old bridge: once the replacement is up, the
    /// session manager the request names was retired with the old daemon, so it is answered
    /// <c>session-manager-gone</c> — and the block rebinds its process on the new daemon and sends the same spawn there
    /// (same command, cwd and placement), the recovery it already has for a daemon that restarted under it. A cancelled
    /// replace sends it to the old daemon, which no longer drains; "Start now on the current server" sends it with the
    /// plan's override. A daemon too old to drain is held here, unsent, on the plan this backend waits on.
    /// </para>
    /// </summary>
    private async Task<BridgeReply> SpawnHoldingForDrainAsync(string? sessionManagerId, Dictionary<string, object?> rpcParams,
        ReplyScope scope, string? correlationId, string? command, HeldPlacement? placement, DrainContinuation continued)
    {
        var ct = GuiRequestCancellation.Token;
        HeldWork? held = null;
        var released = HoldOutcome.Retry;
        string? overridePlan = null;
        try
        {
            while (true)
            {
                // A NAMED manager this backend does not know is refused, as input and resize already
                // were: falling through to the local route started a stale remote id's program on the
                // wrong machine (or had the local daemon answer "not found" about a host it is not).
                var spawnRoute = _pipeline.RouteFor(sessionManagerId);
                if (spawnRoute.RetiredWithDaemon is not null && held is not null
                    && await SuccessorOfAsync(sessionManagerId, ct) is { } successor)
                {
                    // CONTINUE: the session this was typed in is back on the new server (its page reconnected it under
                    // the same session key — or a page that reloaded did). Start it there, through this same path, and
                    // say so to every page (AnnounceContinuedAsync), so the terminal comes back in place even when the
                    // page that asked for it is gone.
                    DiagnosticLog.Log($"[ProcessHandler] held spawn continues on the new server under {successor} (was {sessionManagerId})");
                    sessionManagerId = successor;
                    rpcParams["sessionManagerId"] = successor;
                    continued.OnSessionManager = successor;
                    continued.ConnectionKey = held.Key;
                    released = HoldOutcome.Continue;
                    Flows.Release(held, HoldOutcome.Continue);
                    held = null;
                    continue;
                }
                if (spawnRoute.RetiredWithDaemon is not null)
                {
                    // The manager is gone with its replaced daemon — the same fact a daemon states as
                    // session-manager-gone, and answered with that code so the spawner rebinds its owning
                    // process (now on the new daemon) and resends, as it does for a daemon's own answer.
                    // This is also how held work CONTINUES after a replace.
                    DiagnosticLog.Log($"[ProcessHandler] refused spawn: session manager {sessionManagerId} was retired with its daemon" +
                        (held is not null ? " (held for the update; the block starts it on the new server)" : ""));
                    released = HoldOutcome.Continue;
                    scope.Error("The session server this was started on was replaced", BridgeRefusals.SessionManagerGoneCode);
                    return BridgeReply.AnsweredReply;
                }
                if (!spawnRoute.IsKnown)
                {
                    DiagnosticLog.Log($"[ProcessHandler] refused spawn: unknown session manager {sessionManagerId}");
                    scope.Error("Unknown session server; the process was not started", "unknown-session-manager");
                    return BridgeReply.AnsweredReply;
                }
                var key = spawnRoute.Config.ConnectionKey;

                BridgeReply reply;
                string planId;
                int working, needsInput;
                if (overridePlan is null && Flows.LegacyDrainPlan(key) is { } legacyPlan)
                {
                    // An older daemon cannot drain itself: this backend holds new work on the plan IT waits on.
                    var flow = Flows.Flows().FirstOrDefault(f => f.ConnectionKey == key);
                    (planId, working, needsInput) = (legacyPlan, flow?.Working ?? 0, flow?.NeedsInput ?? 0);
                    reply = default;
                }
                else
                {
                    var bridge = await _pipeline.AcquireAsync(sessionManagerId, scope);
                    if (bridge is null) return BridgeReply.AnsweredReply;
                    if (overridePlan is not null && !overridePlan.StartsWith("legacy:", StringComparison.Ordinal))
                        rpcParams["drainOverride"] = overridePlan;
                    else rpcParams.Remove("drainOverride");
                    reply = await _pipeline.CallAsync(bridge, "process.spawn", rpcParams, scope, ct);
                    if (reply.Answered || !reply.IsRefused || !DrainRefusal.TryRead(reply.Refusal, out planId, out working, out needsInput))
                    {
                        released = overridePlan is not null ? HoldOutcome.StartNow : released;
                        return reply;
                    }
                }

                if (key is null)
                {
                    // Nowhere to hold it (a transport with no connection key): the daemon's words stand.
                    return reply.IsRefused ? reply : BridgeReply.AnsweredReply;
                }
                if (held is null)
                {
                    held = Flows.TryHold(key, planId, new HeldRequest("process.spawn", correlationId, sessionManagerId,
                        ProgramOf(command), rpcParams.TryGetValue("cwd", out var cwd) ? cwd as string : null)
                    {
                        Placement = placement,
                        Command = command,
                        Args = rpcParams.TryGetValue("args", out var heldArgs) ? heldArgs as string[] : null,
                    });
                    if (held is null)
                    {
                        DiagnosticLog.Log($"[ProcessHandler] spawn refused while draining {key}: too many held already");
                        scope.Error($"Not started: {ReplaceFlows.MaxHeldPerHost} terminals are already waiting for the server update on this host. Start it after the update.",
                            "drain-full");
                        return BridgeReply.AnsweredReply;
                    }
                    DiagnosticLog.Log($"[ProcessHandler] spawn held for the server update on {key} (plan {planId})");
                }
                else Flows.StillHeld(held, planId);
                Flows.Drain(key, planId, working, needsInput, legacy: planId.StartsWith("legacy:", StringComparison.Ordinal) || Flows.LegacyDrainPlan(key) is not null);

                var outcome = await Flows.WaitAsync(held, ct);
                switch (outcome)
                {
                    case HoldOutcome.StartNow:
                        overridePlan = held.PlanId;
                        DiagnosticLog.Log($"[ProcessHandler] held spawn on {key}: started now on the current server (the user's override)");
                        break;
                    case HoldOutcome.Expired:
                        released = HoldOutcome.Expired;
                        scope.Error("Not started: it waited too long for the server update on this host. Start it again.", "drain-expired");
                        return BridgeReply.AnsweredReply;
                    default:
                        overridePlan = null;
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The block gave up on it (rpc:cancel): nobody is waiting on an answer.
            return BridgeReply.AnsweredReply;
        }
        finally
        {
            if (held is not null) Flows.Release(held, released);
        }
    }

    /// <summary>
    /// The session manager that took over from <paramref name="retiredId"/> on the new server: the one its page connected
    /// under the same session key on the same host, waited for (bounded by <see cref="SuccessorWait"/>) while the page
    /// reconnects. Null when the retired one carried no key, or nothing came back in time — the block's own recovery
    /// (<c>session-manager-gone</c>) is then what is left.
    /// </summary>
    private async Task<string?> SuccessorOfAsync(string? retiredId, CancellationToken ct)
    {
        if (!_registry.TryGetRetirement(retiredId, out var retirement)
            || retirement.SessionKey is not { Length: > 0 } sessionKey || retirement.ConnectionKey is not { } connectionKey)
            return null;
        var step = TimeSpan.FromMilliseconds(250);
        for (var waited = TimeSpan.Zero; ; waited += step)
        {
            if (_registry.FindBySessionKey(connectionKey, sessionKey) is { } successor) return successor;
            if (waited >= SuccessorWait) return null;
            await Delay(step, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The program a spawn runs, for the held strip's words (its first word, or the args' program).</summary>
    private static string? ProgramOf(string? command)
    {
        var line = command?.Trim();
        if (string.IsNullOrEmpty(line)) return null;
        var first = line.Split(' ', 2)[0];
        var name = first.Replace('\\', '/').Split('/').Last();
        return name.Length is > 0 and <= 64 ? name : null;
    }

    private async Task HandleProcessInputAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        var scope = Scope(ids, sessionManagerId);
        var processId = ProcessIdOf(payload);
        var bridge = await GetConnectedBridgeForInputAsync(sessionManagerId, processId, scope);
        if (bridge is null) return;

        var data = payload.TryGetProperty("data", out var dataEl) ? dataEl.GetString() : null;
        if (processId is null || data is null)
        {
            scope.Error("Missing required 'processId' and/or 'data' parameter");
            return;
        }

        if (BeagleTrace.IsEnabled(BeagleTrace.Category.Routing))
        {
            BeagleTrace.Emit(BeagleTrace.Category.Routing, "process_input", new
            {
                sessionId = sessionManagerId,
                processId,
                dataLength = data.Length,
            });
        }

        // turnStart (B11) survives this hop: the chat marks the write that starts a /claude turn,
        // and the daemon counts it. Rebuilding the params without it was the same loss usePty had.
        var turnStart = payload.TryGetProperty("turnStart", out var turnEl) && turnEl.ValueKind == JsonValueKind.True;
        // typist: the terminal block that typed it, which may get unread keys back (process:take-unread).
        var typist = TypistOf(payload);
        // answers: the program's question a terminal's own reply answers; the daemon passes one reply to each on.
        // typed: the key's number, so the page may send it again when no answer came; its answer goes back to the page.
        var numbered = typist is not null && payload.TryGetProperty("typed", out var typed) && typed.ValueKind == JsonValueKind.Object;
        object rpcParams = numbered ? new { processId, data, typist, typed = payload.GetProperty("typed") }
            : turnStart ? new { processId, data, turnStart }
            : payload.TryGetProperty("answers", out var answers) && answers.ValueKind == JsonValueKind.Object ? new { processId, data, typist, answers }
            : typist is not null ? new { processId, data, typist }
            : new { processId, data };
        // No answer to a write that went out: the program may have it. Without a code the chat took it for not sent, and
        // asked the user a question the program had the answer to. A numbered key goes again under its number, and is typed once.
        var reply = await _pipeline.CallAsync(bridge, "process.input", rpcParams, scope,
            unansweredCode: numbered ? BridgeRequestPipeline.Unreachable : BridgeRefusals.DeliveryUncertainCode);
        // The daemon's own refusal names the process: the daemon reached it and said no. Its code
        // and holder ride along as the attach path's do, so the chat can say WHY it was not sent.
        if (reply.IsRefused)
        {
            var holder = BridgeRefusals.HolderClientId(reply.Refusal);
            var code = holder is not null ? BridgeRefusals.HeldElsewhereCode
                : BridgeRefusals.IsProcessNotFound(reply.Refusal, processId) ? BridgeRefusals.ProcessNotFoundCode
                : BridgeRefusals.InputRefusalCode(reply.Refusal)
                // The page sends a numbered key again after a lost link, or an upgrade that did nothing with it; after no other refusal.
                ?? (!numbered ? null : BridgeRefusals.IsUpgrading(reply.Refusal) ? BridgeRefusals.UpgradingCode : BridgeRefusals.RefusedCode);
            scope.Error(reply.Refusal!.Message ?? "process.input failed", code,
                Fields(("processId", processId), ("holderClientId", holder), ("typedThrough", BridgeRefusals.TypedThrough(reply.Refusal))));
        }
        // The program has it, and the chat's record could not take it: a restart would not show what the user said.
        else if (turnStart && !reply.Answered && reply.TryGetResult(out var sent)
                 && sent.TryGetProperty("unsaved", out var unsaved) && unsaved.ValueKind == JsonValueKind.True)
            scope.Error("The message was sent, but it is not in the chat's record", BridgeRefusals.NotRecordedCode, Fields(("processId", processId)));
        else if (numbered && !reply.Answered && reply.TryGetResult(out var result))
        {
            // Without `typed` in it, the session server is an older one that does not know the number: never sent again.
            _sender.ReplyAs("process:input-ack", ids, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["processId"] = processId,
                ["typed"] = result.TryGetProperty("typed", out var taken) && taken.ValueKind == JsonValueKind.Object ? (object)taken : null,
            });
        }
    }

    /// <summary>What a key typed now would show and go to (<c>process.typing</c>). Behind the keys already sent.</summary>
    private async Task HandleTypingAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        var scope = ReplyScope.ForMethod(_sender, "process:typing", ids);
        var processId = ProcessIdOf(payload);
        if (processId is null)
        {
            scope.Error("Missing required 'processId' parameter");
            return;
        }
        var bridge = await GetConnectedBridgeForInputAsync(sessionManagerId, processId, scope);
        if (bridge is null) return;
        var reply = await _pipeline.CallAsync(bridge, "process.typing", new { processId, typist = TypistOf(payload) }, scope);
        if (reply.Answered) return;
        if (reply.IsRefused || !reply.TryGetResult(out var result))
        {
            scope.Error("process.typing failed",
                BridgeRefusals.IsProcessNotFound(reply.Refusal, processId) ? BridgeRefusals.ProcessNotFoundCode : BridgeRefusals.RefusedCode);
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["processId"] = processId,
            ["shows"] = result.TryGetProperty("shows", out var shows) ? shows.GetString() : null,
            ["place"] = result.TryGetProperty("place", out var place) ? place.GetString() : null,
            ["at"] = result.TryGetProperty("at", out var at) && at.ValueKind == JsonValueKind.Object ? (object)at : null,
            ["shown"] = result.TryGetProperty("shown", out var shown) && shown.ValueKind == JsonValueKind.Object ? (object)shown : null,
        });
    }

    private static string? TypistOf(JsonElement payload) =>
        payload.TryGetProperty("typist", out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    /// <summary>
    /// What this terminal block typed and its program, now ended, never read: the daemon's answer, once. The same bridge
    /// lookup as the keys themselves, so it cannot overtake them. The text is never logged on the way.
    /// </summary>
    private async Task HandleTakeUnreadAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        var scope = ReplyScope.ForMethod(_sender, "process:take-unread", ids);
        var processId = ProcessIdOf(payload);
        var typist = TypistOf(payload);
        if (processId is null || typist is null)
        {
            scope.Error("Missing required 'processId' and/or 'typist' parameter");
            return;
        }
        var bridge = await GetConnectedBridgeForInputAsync(sessionManagerId, processId, scope);
        if (bridge is null) return;

        var reply = await _pipeline.CallAsync(bridge, "process.takeUnread", new { processId, typist }, scope);
        if (reply.Answered) return;
        if (reply.IsRefused || !reply.TryGetResult(out var result))
        {
            scope.Error("process.takeUnread failed");
            return;
        }
        var text = result.TryGetProperty("text", out var el) ? el.GetString() ?? "" : "";
        var withheld = result.TryGetProperty("withheld", out var w) && w.ValueKind == JsonValueKind.True;
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["processId"] = processId, ["text"] = text, ["withheld"] = withheld
        });
    }

    /// <summary>
    /// A whole command for the shell of a terminal ("Run again"): the daemon types it at an empty prompt or says why not,
    /// and unlike keys it is always answered.
    /// </summary>
    private async Task HandleRunCommandAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        var scope = ReplyScope.ForMethod(_sender, "process:run-command", ids);
        var processId = ProcessIdOf(payload);
        var line = payload.TryGetProperty("line", out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
        if (processId is null || string.IsNullOrWhiteSpace(line))
        {
            scope.Error("Missing required 'processId' and/or 'line' parameter");
            return;
        }
        var bridge = await GetConnectedBridgeForInputAsync(sessionManagerId, processId, scope);
        if (bridge is null) return;

        var data = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(line));
        var reply = await _pipeline.CallAsync(bridge, "process.input", new { processId, data, command = true }, scope);
        if (reply.Answered) return;
        if (reply.IsRefused || !reply.TryGetResult(out _))
        {
            scope.Error("The command was not typed", BridgeRefusals.CommandRefusalCode(reply.Refusal));
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal) { ["processId"] = processId });
    }

    /// <summary>
    /// Flow-control acks from a live terminal (terminal/output-flow.ts): how many output bytes it
    /// has consumed, or <c>stop</c> when it will ack no more. The daemon holds the PTY's reader
    /// while too much is unacknowledged (PtyOutputPump). Sent on as a notification and never
    /// answered — no reply, no deadline, and no error to the page: an ack from a closing terminal
    /// after the connection dropped is not a failure anyone needs told about, and the daemon turns
    /// flow control off itself on the next attach, on release, and when acks stop coming.
    /// </summary>
    private async Task HandleAckOutputAsync(JsonElement payload)
    {
        var sessionManagerId = SessionManagerIdOf(RequestIds.From(payload));
        var processId = ProcessIdOf(payload);
        if (processId is null) return;
        var stop = payload.TryGetProperty("stop", out var s) && s.ValueKind == JsonValueKind.True;
        long bytes = 0;
        if (payload.TryGetProperty("bytes", out var b) && b.ValueKind == JsonValueKind.Number) b.TryGetInt64(out bytes);
        const string rpcMethod = "process.ackOutput";

        // A NAMED manager this backend does not know is never defaulted to the local daemon
        // (GetConnectedBridgeForInputAsync: same reason).
        var route = _pipeline.RouteFor(sessionManagerId);
        if (!route.IsKnown) return;
        try
        {
            var bridge = route.Manager.CanReportConnectedBridge
                ? route.Manager.TryGetConnectedBridge(route.Config)
                : await route.Manager.GetOrCreateBridgeAsync(route.Config);
            if (bridge is null) return;
            await bridge.SendNotificationAsync(rpcMethod, stop ? new { processId, stop } : (object)new { processId, bytes });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProcessHandler] {rpcMethod} for {processId} not delivered: {ex.Message}");
        }
    }

    private async Task HandleProcessResizeAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        var scope = Scope(ids, sessionManagerId);
        var processId = ProcessIdOf(payload);
        var bridge = await GetConnectedBridgeForInputAsync(sessionManagerId, processId, scope);
        if (bridge is null) return;

        var cols = IntOf(payload, "cols");
        var rows = IntOf(payload, "rows");
        if (processId is null || cols is null || rows is null)
        {
            scope.Error("Missing required 'processId', 'cols', or 'rows' parameter");
            return;
        }

        var resizeParams = new Dictionary<string, object?>
        {
            ["processId"] = processId,
            ["cols"] = cols,
            ["rows"] = rows,
        };
        AddCellSize(payload, resizeParams);
        var reply = await _pipeline.CallAsync(bridge, "process.resize", resizeParams, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            scope.Error(reply.Refusal!.Message ?? "process.resize failed", data: Fields(("processId", processId)));
            return;
        }
        if (reply.TryGetResult(out var result))
            _sender.Send("process:resized", MessageSenderReplyExtensions.Flatten(result));
    }

    private async Task HandleProcessKillAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        var scope = Scope(ids, sessionManagerId);
        // As for attach: only the host the request named may say the process is gone.
        var killRoute = _pipeline.RouteFor(sessionManagerId);
        var answeredByNamedHost = killRoute.IsKnown;
        if (killRoute.RetiredWithDaemon is not null && ProcessIdOf(payload) is { } goneId)
        {
            // Its daemon was replaced: the process is already gone, which is what a kill wants.
            scope.Error(DaemonReplacedMessage, BridgeRefusals.ProcessNotFoundCode, Fields(("processId", goneId)));
            return;
        }
        var bridge = await _pipeline.AcquireAsync(sessionManagerId, scope);
        if (bridge is null) return;

        var processId = ProcessIdOf(payload);
        if (processId is null)
        {
            scope.Error("Missing required 'processId' parameter");
            return;
        }

        if (BeagleTrace.IsEnabled(BeagleTrace.Category.Routing))
        {
            BeagleTrace.Emit(BeagleTrace.Category.Routing, "process_signal", new
            {
                sessionId = sessionManagerId,
                processId,
                signal = "kill",
            });
        }

        var reply = await _pipeline.CallAsync(bridge, "process.kill", new { processId }, scope);
        if (reply.Answered) return;

        if (reply.IsRefused)
        {
            // The owning daemon has no such process: it already ended (a CLI that exited while
            // no window watched, or a kill that landed before a retry). The caller wanted it
            // stopped, and it is — tagged so a Close can settle instead of failing for good.
            var gone = answeredByNamedHost && BridgeRefusals.IsProcessNotFound(reply.Refusal, processId);
            scope.Error(reply.Refusal!.Message ?? "process.kill failed",
                gone ? BridgeRefusals.ProcessNotFoundCode : null, Fields(("processId", processId)));
            return;
        }

        scope.ResultAs("process:killed", Fields(("processId", processId)));
    }

    private Task HandleProcessBackgroundAsync(JsonElement payload)
        => RelayStateChangeAsync(payload, "process.background");

    private Task HandleProcessForegroundAsync(JsonElement payload)
        => RelayStateChangeAsync(payload, "process.foreground");

    /// <summary>
    /// fg for a Ctrl+Z-suspended program. The reply (<c>{processId, resumed, suspended}</c>) is the
    /// answer; the daemon's own <c>process.resumed</c> notification is what moves the block.
    /// </summary>
    private Task HandleProcessResumeAsync(JsonElement payload)
        => RelayStateChangeAsync(payload, "process.resume", "process:resume:result");

    /// <summary>
    /// background / foreground / resume: one RPC naming a process. A failure is always answered; the result only
    /// where the page waits for it (<paramref name="resultType"/>).
    /// </summary>
    private async Task RelayStateChangeAsync(JsonElement payload, string rpcMethod, string? resultType = null)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        var scope = Scope(ids, sessionManagerId);
        var bridge = await _pipeline.AcquireAsync(sessionManagerId, scope);
        if (bridge is null) return;

        var processId = ProcessIdOf(payload);
        if (processId is null)
        {
            scope.Error("Missing required 'processId' parameter");
            return;
        }

        var reply = await _pipeline.CallAsync(bridge, rpcMethod, new { processId }, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            scope.Error(reply.Refusal!.Message ?? $"{rpcMethod} failed", data: Fields(("processId", processId)));
            return;
        }
        if (!reply.TryGetResult(out var result))
        {
            scope.Error(BridgeRefusals.NoResult(rpcMethod));
            return;
        }
        if (resultType is not null) scope.ResultAs(resultType, MessageSenderReplyExtensions.Flatten(result));
    }

    private async Task HandleProcessAttachAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        // An unregistered manager id is answered from the LOCAL bridge. That keeps a local process
        // reachable across a backend restart, but a stale REMOTE id is then asked of the wrong
        // daemon — whose "not found" is true of itself and says nothing about the host the process
        // lives on. Only an answer from the host the request named may be passed on as proof.
        var attachRoute = _pipeline.RouteFor(sessionManagerId);
        var answeredByNamedHost = attachRoute.IsKnown;
        // Both ids are on the scope BEFORE the bridge is acquired. A host that will not connect is
        // the most likely way a reattach fails, and that failure used to name neither: the chat
        // matches its attach failure on processId and budgets silence on correlationId.
        var processId = ProcessIdOf(payload);
        if (processId is null)
        {
            Scope(ids, sessionManagerId).Error("Missing required 'processId' parameter");
            return;
        }
        var scope = Scope(ids, sessionManagerId, attachProcessId: processId);

        // Retired with its replaced daemon: the process is gone, and that is known HERE. Asking the
        // local daemon (the unknown-id fallback) got a "not found" true only of itself, which proved
        // nothing, so the pane stayed live-looking over a dead terminal.
        if (attachRoute.RetiredWithDaemon is not null)
        {
            DiagnosticLog.Log($"[ProcessHandler] attach {processId}: its daemon was replaced ({sessionManagerId})");
            scope.Error(DaemonReplacedMessage, BridgeRefusals.DaemonRestartedCode);
            return;
        }

        var bridge = await _pipeline.AcquireAsync(sessionManagerId, scope);
        if (bridge is null) return;

        var rpcParams = new Dictionary<string, object?> { ["processId"] = processId };
        if (IntOf(payload, "cols") is { } cols) rpcParams["cols"] = cols;
        if (IntOf(payload, "rows") is { } rows) rpcParams["rows"] = rows;
        AddCellSize(payload, rpcParams);
        // Forwarded only as a STRING naming the holder to displace (see the daemon's
        // AttachTakeover): the daemon ignores a bare `true`, and the frontend no longer sends one —
        // a reload re-attaches through this same bridge client, so no takeover is needed, and a
        // foreign live holder is meant to be refused, not stolen from.
        if (payload.TryGetProperty("takeover", out var takeoverEl) && takeoverEl.ValueKind == JsonValueKind.String
            && takeoverEl.GetString() is { Length: > 0 } takeoverHolder)
            rpcParams["takeover"] = takeoverHolder;
        // A chat's window that asks for older pages itself (chat:history).
        if (payload.TryGetProperty("page", out var pageEl) && pageEl.ValueKind == JsonValueKind.True)
            rpcParams["page"] = true;

        var reply = await _pipeline.CallAsync(bridge, "process.attach", rpcParams, scope);
        if (reply.Answered) return;

        if (reply.IsRefused)
        {
            // A refusal names the live holder: "held by another window" (the process is alive,
            // keep the block and say so) is not "gone" (forget the linkage). And only the named
            // host's structured not-found proves the process is gone — anything else (busy, a
            // transient fault, an older daemon's bare text) must not make the frontend forget.
            var holder = BridgeRefusals.HolderClientId(reply.Refusal);
            var code = holder is not null ? BridgeRefusals.HeldElsewhereCode
                : answeredByNamedHost && BridgeRefusals.IsProcessNotFound(reply.Refusal, processId)
                    ? BridgeRefusals.ProcessNotFoundCode
                    : BridgeRefusals.InputRefusalCode(reply.Refusal) == BridgeRefusals.ChatRestingCode
                        ? BridgeRefusals.ChatRestingCode : null;
            scope.Error(reply.Refusal!.Message ?? "process.attach failed", code,
                Fields(("holderClientId", holder)));
            return;
        }

        if (!reply.TryGetResult(out var result))
        {
            // Not "not-found": a result-less answer proves nothing about the process.
            scope.Error(BridgeRefusals.NoResult("process.attach"));
            return;
        }
        _sender.Send("process:attached", MessageSenderReplyExtensions.Flatten(result));
    }

    /// <summary>
    /// The persisted stream of a pipes process the daemon no longer runs (a /claude chat that
    /// died with a previous daemon), or — with <c>forget: true</c> — its deletion. A request /
    /// reply pair: the frontend awaits <c>process:transcript:result</c> / <c>:error</c> through
    /// <c>rpc.ts</c>, so every id the request carried is echoed.
    /// </summary>
    private async Task HandleProcessTranscriptAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        var scope = ReplyScope.ForMethod(_sender, "process:transcript", ids);

        var processId = ProcessIdOf(payload);
        if (processId is null)
        {
            scope.Error("Missing required 'processId' parameter");
            return;
        }

        var rpcParams = new Dictionary<string, object?> { ["processId"] = processId };
        if (payload.TryGetProperty("forget", out var forgetEl) && forgetEl.ValueKind == JsonValueKind.True)
            rpcParams["forget"] = true;
        if (payload.TryGetProperty("includeArchive", out var archiveEl) && archiveEl.ValueKind == JsonValueKind.True)
            rpcParams["includeArchive"] = true;
        if (payload.TryGetProperty("page", out var pageEl) && pageEl.ValueKind == JsonValueKind.True)
            rpcParams["page"] = true;

        var reply = await _pipeline.SendAsync(sessionManagerId, "process.transcript", rpcParams, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            scope.Error(reply.Refusal!.Message ?? "process.transcript failed");
            return;
        }
        if (!reply.TryGetResult(out var result))
        {
            scope.Error(BridgeRefusals.NoResult("process.transcript"));
            return;
        }

        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId,
            ["result"] = result.Clone(),
        });
    }

    /// <summary>
    /// A recorded GitHub Copilot SDK chat's transcript, read back from the host that ran it — the SDK is gone, so this
    /// is all that restores one: read-only, offering an ACP chat instead. Request / reply like <c>process:transcript</c>
    /// (<c>copilot:transcript:result</c> / <c>:error</c>). Never deletes: a transcript is core data.
    /// </summary>
    private async Task HandleCopilotTranscriptAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        var scope = ReplyScope.ForMethod(_sender, "copilot:transcript", ids);

        if (ids.SessionId is not { Length: > 0 } sessionId)
        {
            scope.Error("Missing required 'sessionId' parameter");
            return;
        }

        var reply = await _pipeline.SendAsync(sessionManagerId, "copilot.transcript",
            new Dictionary<string, object?> { ["sessionId"] = sessionId }, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            scope.Error(reply.Refusal!.Message ?? "copilot.transcript failed");
            return;
        }
        if (!reply.TryGetResult(out var result))
        {
            scope.Error(BridgeRefusals.NoResult("copilot.transcript"));
            return;
        }

        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId,
            ["result"] = result.Clone(),
        });
    }

    /// <summary>
    /// The last screen lines of the named processes (one session manager), for docked cards. A request /
    /// reply pair like <c>process:transcript</c>. An older daemon has no <c>process.preview</c>: that
    /// surfaces as an error the card treats as "no preview", never as a failure of the terminal.
    /// </summary>
    private async Task HandleProcessPreviewAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        var scope = ReplyScope.ForMethod(_sender, "process:preview", ids);

        var processIds = new List<string>();
        if (payload.TryGetProperty("processIds", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var el in arr.EnumerateArray())
                if (el.ValueKind == JsonValueKind.String && el.GetString() is { Length: > 0 } pid)
                    processIds.Add(pid);
        if (processIds.Count == 0)
        {
            scope.Error("Missing required 'processIds' parameter");
            return;
        }

        var reply = await _pipeline.SendAsync(sessionManagerId, "process.preview",
            new Dictionary<string, object?> { ["processIds"] = processIds }, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            scope.Error(reply.Refusal!.Message ?? "process.preview failed");
            return;
        }
        if (!reply.TryGetResult(out var result))
        {
            scope.Error(BridgeRefusals.NoResult("process.preview"));
            return;
        }

        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId,
            ["result"] = result.Clone(),
        });
    }

    /// <summary>
    /// What each background command or job is and how the dock first draws it: decided by the daemon of the host it
    /// runs on (<c>process.describeWork</c>), whose config may name more commands. The window keeps those lists, so it
    /// passes the command lines. An older daemon has no such method; the dock then shows them as plain commands.
    /// </summary>
    private async Task HandleDescribeWorkAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        var scope = ReplyScope.ForMethod(_sender, "process:describe-work", ids);
        if (!payload.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            scope.Error("Missing required 'items' parameter");
            return;
        }
        var reply = await _pipeline.SendAsync(sessionManagerId, "process.describeWork",
            new Dictionary<string, object?> { ["items"] = items.Clone() }, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            scope.Error(reply.Refusal!.Message ?? "process.describeWork failed");
            return;
        }
        if (!reply.TryGetResult(out var result))
        {
            scope.Error(BridgeRefusals.NoResult("process.describeWork"));
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId,
            ["result"] = result.Clone(),
        });
    }

    /// <summary>
    /// Which file a path a terminal printed names. Its own host's daemon decides (process.resolvePath):
    /// only it can see where each process in the terminal is working.
    /// </summary>
    private async Task HandleResolvePathAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        var scope = ReplyScope.ForMethod(_sender, "process:resolve-path", ids);
        string? Str(string name) =>
            payload.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        if (Str("path") is not { Length: > 0 and <= 4096 } path)
        {
            scope.Error("Missing required 'path' parameter");
            return;
        }
        var args = new Dictionary<string, object?>(StringComparer.Ordinal) { ["path"] = path };
        if (Str("processId") is { Length: > 0 and <= 128 } processId) args["processId"] = processId;
        if (Str("fallbackCwd") is { Length: > 0 and <= 4096 } fallback) args["fallbackCwd"] = fallback;

        var reply = await _pipeline.SendHostWorkAsync(sessionManagerId, "process.resolvePath", args, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            // With its code: a caller goes on with the path as typed unless it is told the folder is on another host.
            scope.Error(reply.Refusal!.Message ?? "process.resolvePath failed", BridgeRefusals.DataString(reply.Refusal, "code"));
            return;
        }
        if (!reply.TryGetResult(out var result))
        {
            scope.Error(BridgeRefusals.NoResult("process.resolvePath"));
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["path"] = result.TryGetProperty("path", out var rp) && rp.ValueKind == JsonValueKind.String ? rp.GetString() : null,
            ["exists"] = result.TryGetProperty("exists", out var ex) && ex.ValueKind == JsonValueKind.True,
        });
    }

    /// <summary>
    /// <c>process:open-url {processId, url}</c>: a link a terminal printed, followed on a device that cannot reach the address, is
    /// opened by the window that holds the terminal, and by no other (<c>process.followUrl</c>).
    /// </summary>
    private async Task HandleOpenUrlAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var scope = ReplyScope.ForMethod(_sender, "process:open-url", ids);
        if (ProcessIdOf(payload) is not { Length: > 0 } processId
            || !payload.TryGetProperty("url", out var u) || u.ValueKind != JsonValueKind.String || !Uri.TryCreate(u.GetString(), UriKind.Absolute, out var url))
        {
            scope.Error("Missing required 'processId' or 'url' parameter");
            return;
        }
        var reply = await _pipeline.SendAsync(SessionManagerIdOf(ids), "process.followUrl",
            new Dictionary<string, object?> { ["processId"] = processId, ["url"] = url.AbsoluteUri }, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
            scope.Error(reply.Refusal!.Code == JsonRpcProtocol.MethodNotFound
                ? "BeagleTerm on that computer is too old for this. Update it there."
                : reply.Refusal.Message ?? "process.followUrl failed");
        else scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal) { ["processId"] = processId });
    }

    /// <summary>
    /// The user read an agent's ended turn in the Inbox. The daemon keeps the turn until it is read, so a window
    /// that is reloaded or updated comes back to it; this is the read.
    /// </summary>
    private async Task HandleSettleOutcomeAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        var scope = ReplyScope.ForMethod(_sender, "process:settle-outcome", ids);
        var processId = ProcessIdOf(payload);
        if (processId is null)
        {
            scope.Error("Missing required 'processId' parameter");
            return;
        }

        // `at`: which outcome the user read. The daemon settles that one only; a turn that ended since stays in every Inbox.
        var args = new Dictionary<string, object?> { ["processId"] = processId };
        if (payload.TryGetProperty("at", out var at) && at.ValueKind == JsonValueKind.Number && at.TryGetInt64(out var atMs)) args["at"] = atMs;
        var reply = await _pipeline.SendAsync(sessionManagerId, "process.settleOutcome", args, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            scope.Error(reply.Refusal!.Message ?? "process.settleOutcome failed");
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal) { ["processId"] = processId });
    }

    /// <summary>
    /// <c>process:set-attention {processId, clear}</c> or <c>{processId, ignored}</c> → <c>process.setAttention</c> on the
    /// host the terminal is on: the user cleared the ask they were shown, or ignores the terminal. The daemon decides what
    /// that hides (its <c>WaitAttention</c>); the reply carries the <c>attention</c> that holds now.
    /// </summary>
    private async Task HandleSetAttentionAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var scope = ReplyScope.ForMethod(_sender, "process:set-attention", ids);
        var processId = ProcessIdOf(payload);
        var args = new Dictionary<string, object?> { ["processId"] = processId };
        if (payload.TryGetProperty("clear", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt64(out var ask)) args["clear"] = ask;
        if (payload.TryGetProperty("ignored", out var i) && i.ValueKind is JsonValueKind.True or JsonValueKind.False) args["ignored"] = i.GetBoolean();
        if (processId is null || args.Count != 2)
        {
            scope.Error("Missing 'processId', or not one of 'clear' and 'ignored'", "bad-request");
            return;
        }
        var reply = await _pipeline.SendAsync(SessionManagerIdOf(ids), "process.setAttention", Window.Into(args), scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            scope.Error(reply.Refusal!.Message ?? "process.setAttention failed", reply.Refusal.Code == -32601 ? "unsupported" : null);
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["processId"] = processId,
            ["cleared"] = reply.Result is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("cleared", out var done) && done.ValueKind == JsonValueKind.True,
            ["attention"] = reply.Result is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty("attention", out var now) ? now : null,
        });
    }

    /// <summary>
    /// "New terminal here": <c>process:spawnInProject {project, sessionManagerId?}</c> → <c>process.spawnInProject</c> on
    /// the host the request is routed to. Only a project KEY is relayed — the daemon decides the folder (its own record
    /// of the project) and the program (the user's shell, or one of the host's Windows shells by name), so no client names
    /// a path or a command here. The web host
    /// allows it only for a device with the Full terminal scope (DeviceGate; W3-contract.md §3.6).
    /// </summary>
    private async Task HandleSpawnInProjectAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        var scope = ReplyScope.ForMethod(_sender, "process:spawnInProject", ids);
        var project = payload.TryGetProperty("project", out var pk) && pk.ValueKind == JsonValueKind.String
            && pk.GetString() is { Length: > 0 and <= MaxProjectKeyChars } key ? key : null;
        if (project is null)
        {
            scope.Error("Missing 'project'", "bad-request");
            return;
        }
        var reply = await _pipeline.SendAsync(sessionManagerId, "process.spawnInProject",
            JsonPayload.String(payload, "shell") is { Length: > 0 and <= 32 } shell
                ? new Dictionary<string, object?> { ["project"] = project, ["shell"] = shell }
                : new Dictionary<string, object?> { ["project"] = project }, scope);
        if (reply.Answered) return;
        if (reply.IsRefused || !reply.TryGetResult(out var result) || result.ValueKind != JsonValueKind.Object)
        {
            var data = reply.Refusal?.Data;
            var reason = data is { ValueKind: JsonValueKind.Object } d && d.TryGetProperty("reason", out var r)
                && r.ValueKind == JsonValueKind.String && r.GetString() is { Length: > 0 and <= 32 } word ? word : "spawn-failed";
            scope.Error(reply.Refusal?.Message ?? "The terminal could not be started", reason);
            return;
        }
        string? Str(string name) => result.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["processId"] = Str("processId"),
            ["sessionManagerId"] = Str("sessionManagerId"),
            ["name"] = Str("name"),
        });
    }

    /// <summary>
    /// <c>shell:list {sessionManagerId}</c> → <c>shell.list</c> on that host: the Windows shells it can open, or why not
    /// (docs/features/windows-shells.md). Answered <c>shell:list:result</c> with the daemon's reply as it stands.
    /// </summary>
    private async Task HandleShellListAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var scope = ReplyScope.ForMethod(_sender, "shell:list", ids);
        var reply = await _pipeline.SendAsync(SessionManagerIdOf(ids), "shell.list", new Dictionary<string, object?>(), scope);
        if (reply.Answered) return;
        if (reply.IsRefused || !reply.TryGetResult(out var result) || result.ValueKind != JsonValueKind.Object)
        {
            // -32601: a session server from before it had Windows shells.
            scope.Error(reply.Refusal?.Message ?? "shell.list failed", reply.Refusal?.Code == -32601 ? "unsupported" : null);
            return;
        }
        scope.Result(MessageSenderReplyExtensions.Flatten(result));
    }

    private const int MaxProjectKeyChars = 2048;

    /// <summary>The most terminals one look names (the daemon holds the real bound, <c>InboxFollow</c>).</summary>
    private const int MaxLookProcesses = 8;

    /// <summary>
    /// A page says which terminals of one host it is showing the user (focused, foreground, active desktop):
    /// relayed as the window to that host's daemon (<c>process.look</c>), which times the dwell and decides
    /// what the look reads (<c>InboxRule</c>). The page decides nothing; an empty list ends the look.
    /// </summary>
    /// <summary>
    /// <c>process:place {processId}</c> → <c>process.place</c> on the named host: a pipes chat's place read now (cwd,
    /// repository, branch, git summary). Answered <c>process:place:result {processId, place}</c>.
    /// </summary>
    private async Task HandlePlaceAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        var scope = ReplyScope.ForMethod(_sender, "process:place", ids);
        if (ProcessIdOf(payload) is not { } processId)
        {
            scope.Error("Missing required 'processId' parameter");
            return;
        }
        var reply = await _pipeline.SendAsync(sessionManagerId, "process.place",
            new Dictionary<string, object?> { ["processId"] = processId }, scope);
        if (reply.Answered) return;
        if (reply.IsRefused || !reply.TryGetResult(out var result) || result.ValueKind != JsonValueKind.Object)
        {
            scope.Error(reply.Refusal?.Message ?? "process.place failed",
                reply.Refusal?.Code == -32601 ? "unsupported" : null);
            return;
        }
        scope.Result(MessageSenderReplyExtensions.Flatten(result));
    }

    /// <summary>
    /// <c>process:thread-diff {processId, itemId}</c> → <c>process.threadDiff</c> on the chat's host: what the thread of that
    /// chat changed in its own folder. Answered <c>{diff, truncated, branch}</c>.
    /// </summary>
    private async Task HandleThreadDiffAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        var scope = ReplyScope.ForMethod(_sender, "process:thread-diff", ids);
        if (ProcessIdOf(payload) is not { } processId || JsonPayload.String(payload, "itemId") is not { Length: > 0 } itemId)
        {
            scope.Error("Missing required 'processId' and/or 'itemId' parameter");
            return;
        }
        var reply = await _pipeline.SendAsync(sessionManagerId, "process.threadDiff",
            new Dictionary<string, object?> { ["processId"] = processId, ["itemId"] = itemId }, scope);
        if (reply.Answered) return;
        if (reply.IsRefused || !reply.TryGetResult(out var result) || result.ValueKind != JsonValueKind.Object)
        {
            scope.Error(reply.Refusal?.Message ?? "The changes could not be read.");
            return;
        }
        scope.Result(MessageSenderReplyExtensions.Flatten(result));
    }

    /// <summary>
    /// <c>process:thread-hint {processId, text}</c> → <c>process.threadHint</c> on the chat's host: whether text still being
    /// typed looks like separate work. Answered <c>{title}</c>. Cancellable: the page asks again when the text changes.
    /// </summary>
    private async Task HandleThreadHintAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var scope = ReplyScope.ForMethod(_sender, "process:thread-hint", ids);
        if (ProcessIdOf(payload) is not { } processId || JsonPayload.String(payload, "text") is not { Length: > 0 } text)
        {
            scope.Error("Missing required 'processId' and/or 'text' parameter");
            return;
        }
        var reply = await _pipeline.SendAsync(SessionManagerIdOf(ids), "process.threadHint",
            new Dictionary<string, object?> { ["processId"] = processId, ["text"] = text }, scope, GuiRequestCancellation.Token);
        if (reply.Answered) return;
        if (reply.IsRefused || !reply.TryGetResult(out var result) || result.ValueKind != JsonValueKind.Object)
        {
            scope.Error(reply.Refusal?.Message ?? "The text could not be checked.");
            return;
        }
        scope.Result(MessageSenderReplyExtensions.Flatten(result));
    }

    /// <summary>
    /// <c>process:report-waits {sessionManagerId, source, ttlMs?, terminals}</c> → <c>process.reportWaits</c> on that
    /// session manager's host, as the window: facts the page holds about what that host's terminals wait on (a run
    /// another daemon watches, joined to the terminal that started it). Relayed as given — the daemon bounds every field
    /// and decides the why-line from them; nothing here reads them. Answered <c>{accepted}</c>.
    /// </summary>
    private async Task HandleReportWaitsAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        var scope = ReplyScope.ForMethod(_sender, "process:report-waits", ids);
        if (!payload.TryGetProperty("source", out var source) || source.ValueKind != JsonValueKind.String
            || !payload.TryGetProperty("terminals", out var terminals) || terminals.ValueKind != JsonValueKind.Array)
        {
            scope.Error("Missing 'source' or 'terminals'", "bad-request");
            return;
        }
        var args = new Dictionary<string, object?> { ["source"] = source.GetString(), ["terminals"] = terminals.Clone() };
        if (payload.TryGetProperty("ttlMs", out var ttl) && ttl.ValueKind == JsonValueKind.Number) args["ttlMs"] = ttl.Clone();
        var reply = await _pipeline.SendAsync(sessionManagerId, "process.reportWaits", Window.Into(args), scope);
        if (reply.Answered) return;
        if (reply.IsRefused || !reply.TryGetResult(out var result))
        {
            // A host whose daemon predates the why-line simply shows none.
            scope.Error(reply.Refusal?.Message ?? "process.reportWaits failed", reply.Refusal?.Code == -32601 ? "unsupported" : null);
            return;
        }
        scope.Result(MessageSenderReplyExtensions.Flatten(result));
    }

    private async Task HandleLookAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        var scope = ReplyScope.ForMethod(_sender, "process:look", ids);
        var viewer = payload.TryGetProperty("viewer", out var v) && v.ValueKind == JsonValueKind.String
            && v.GetString() is { Length: > 0 and <= 64 } vs ? vs : null;
        var seq = payload.TryGetProperty("seq", out var q) && q.ValueKind == JsonValueKind.Number && q.TryGetInt64(out var n) ? n : (long?)null;
        var processIds = new List<string>();
        if (payload.TryGetProperty("processIds", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var el in arr.EnumerateArray())
                if (processIds.Count < MaxLookProcesses && el.ValueKind == JsonValueKind.String && el.GetString() is { Length: > 0 and <= 64 } id)
                    processIds.Add(id);
        if (viewer is null || seq is null)
        {
            scope.Error("Missing 'viewer' or 'seq'", "bad-request");
            return;
        }

        var reply = await _pipeline.SendAsync(sessionManagerId, "process.look",
            Window.Into(new Dictionary<string, object?> { ["viewer"] = viewer, ["seq"] = seq, ["processIds"] = processIds }), scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            // A host whose daemon predates looks simply does not follow them.
            scope.Error(reply.Refusal!.Message ?? "process.look failed",
                reply.Refusal.Code == -32601 ? "unsupported" : null);
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal) { ["viewer"] = viewer, ["seq"] = seq });
    }

    /// <summary>
    /// <c>process:listActivity {needsInput?}</c> → <c>process.listActivity</c>: every live terminal on the host and
    /// its activity — what a client that just connected needs before the next <c>process:activity</c> push (the
    /// web host's phones, docs/design/web-client/W3-contract.md §3.4). Routed like every read (the named session
    /// manager's host, else the local daemon). Only display fields are relayed: no pid, no command line.
    /// </summary>
    private async Task HandleListActivityAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        var scope = ReplyScope.ForMethod(_sender, "process:listActivity", ids);
        var args = new Dictionary<string, object?>();
        if (payload.TryGetProperty("needsInput", out var n) && n.ValueKind == JsonValueKind.True) args["needsInput"] = true;
        if (await _pipeline.AcquireAsync(sessionManagerId, scope) is not { } bridge) return;
        var reply = await _pipeline.CallAsync(bridge, "process.listActivity", args, scope);
        if (reply.Answered) return;
        if (reply.IsRefused || !reply.TryGetResult(out var result) || result.ValueKind != JsonValueKind.Object)
        {
            scope.Error(reply.Refusal?.Message ?? "process.listActivity failed");
            return;
        }
        var rows = new List<Dictionary<string, object?>>();
        if (result.TryGetProperty("processes", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var row in list.EnumerateArray().Take(MaxActivityRows))
            {
                if (row.ValueKind != JsonValueKind.Object) continue;
                var shown = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var field in ActivityRowFields)
                    if (row.TryGetProperty(field, out var v) && v.ValueKind != JsonValueKind.Null) shown[field] = v.Clone();
                rows.Add(shown);
            }
        await FillMailAsync(rows, bridge);
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["processes"] = rows,
            ["daemonInstanceId"] = result.TryGetProperty("daemonInstanceId", out var d) ? d.Clone() : null,
        });
    }

    /// <summary>
    /// <c>process:promptCaches</c> and <c>process:setPromptCacheWarning {tokens}</c>: what answering a host's paused agents costs, and from
    /// how many tokens on it says so. The host decides both.
    /// </summary>
    private async Task RelayPromptCacheAsync(string method, string rpcMethod, JsonElement payload, Dictionary<string, object?> args)
    {
        var ids = RequestIds.From(payload);
        var scope = ReplyScope.ForMethod(_sender, method, ids);
        var reply = await _pipeline.SendAsync(SessionManagerIdOf(ids), rpcMethod, args, scope);
        if (reply.Answered) return;
        if (reply.IsRefused || !reply.TryGetResult(out var result) || result.ValueKind != JsonValueKind.Object)
        {
            scope.Error(reply.Refusal is { Code: JsonRpcProtocol.MethodNotFound } ? "This host's session server is too old for this"
                : reply.Refusal?.Message ?? BridgeRefusals.NoResult(rpcMethod));
            return;
        }
        scope.Result(result.EnumerateObject().ToDictionary(f => f.Name, f => (object?)f.Value.Clone(), StringComparer.Ordinal));
    }

    /// <summary>
    /// A daemon from before <c>mail</c> on its activity rows still counts unread mail in <c>msg.directory</c>: its rows
    /// are filled from there, so a page that loads shows the same true count from either. Costs nothing on a daemon that
    /// says it, and a daemon with neither simply shows no count.
    /// </summary>
    private static async Task FillMailAsync(List<Dictionary<string, object?>> rows, ISessionBridge bridge)
    {
        if (rows.Count == 0 || rows.Any(r => r.ContainsKey("mail"))) return;
        JsonElement list;
        try
        {
            var reply = await bridge.SendRequestAsync("msg.directory", new Dictionary<string, object?>());
            if (reply.IsError || reply.Result is not { ValueKind: JsonValueKind.Object } result
                || !result.TryGetProperty("processes", out list) || list.ValueKind != JsonValueKind.Array) return;
        }
        catch (Exception ex)
        {
            // The listing itself was answered: it goes out without the count rather than not at all.
            DiagnosticLog.Log($"[ProcessHandler] msg.directory for unread mail: {ex.GetType().Name}");
            return;
        }
        var unread = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in list.EnumerateArray())
            if (row.ValueKind == JsonValueKind.Object && ProcessIdOf(row) is { } id
                && row.TryGetProperty("unread", out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out var count))
                unread[id] = count;
        foreach (var row in rows)
            if (row.TryGetValue("processId", out var v) && v is JsonElement { ValueKind: JsonValueKind.String } e
                && unread.TryGetValue(e.GetString()!, out var count))
                row["mail"] = new { unread = count };
    }

    private const int MaxActivityRows = 500;

    /// <summary>
    /// What <c>process:listActivity</c> relays of a daemon row: the fields <c>process:activity</c> also carries. The
    /// name comes with its source and the command line beside it (docs/design/terminal-names.md): a name relayed without
    /// <c>nameSource</c> reads as an old daemon's spawn name, and the phone fell back to naming the terminal itself.
    /// </summary>
    internal static readonly string[] ActivityRowFields =
        ["processId", "sessionManagerId", "name", "nameSource", "commandLine", "spawnName", "turnStartedAt", "state", "stateSince", "phase",
         "startedAt", "lastOutputAt", "evidence", "background", "tags", "readonly", "ended", "badges", "programStatus", "agent",
         "title", "mail", "status", "progress", "progressState", "userVars", "outcome", "project", "folder", "pane",
         // Who holds it, as THIS window sees it (the daemon's ProcessHolding): a "held in another window" card re-checks it.
         "held", "holderClientId",
         // Gone quiet while working, as the daemon decided it (ActivityQuiet): the window never decides it from lastOutputAt.
         "quiet",
         // Its activity is flowing (ActivityFlow): the working ring turns. process:flow carries the changes after this.
         "flowing",
         // Is it stuck, and on what (the daemon's ActivityWhy), and the newest sign of life it is measured from.
         "why", "lastActivityAt",
         // What the user cleared or ignored of its wait (WaitAttention): without it a reload brings a cleared entry back.
         "attention",
         // The account question it stands at, with its choices: the window puts all terminals at it in one entry.
         "prompt",
         // A service's terminal: a client lists it with the services.
         "service"];

    /// <summary>
    /// <c>process:messages {processId}</c> → <c>msg.waiting</c>: the messages that wait unread in a terminal's mailbox,
    /// for the user to look at — <c>{processId, unread, messages}</c>. Looking never takes one from the agent. A daemon
    /// from before <c>msg.waiting</c> is asked the same of <c>msg.recv</c> with <c>peek</c>, which takes nothing either.
    /// </summary>
    private async Task HandleMessagesAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        var scope = ReplyScope.ForMethod(_sender, "process:messages", ids);
        if (ProcessIdOf(payload) is not { Length: <= 128 } processId)
        {
            scope.Error("Missing 'processId'", "bad-request");
            return;
        }
        var reply = await _pipeline.SendAsync(sessionManagerId, "msg.waiting",
            Window.Into(new Dictionary<string, object?> { ["processId"] = processId }), scope);
        if (reply.Answered) return;
        var older = reply.Refusal?.Code == -32601;
        if (older)
        {
            reply = await _pipeline.SendAsync(sessionManagerId, "msg.recv",
                Window.Into(new Dictionary<string, object?> { ["as"] = processId, ["peek"] = true, ["max"] = 100 }), scope);
            if (reply.Answered) return;
            // It lets only the desktop window look this way, so a phone cannot: say why, not its refusal.
            if (reply.IsRefused)
            {
                scope.Error("This host runs an older BeagleTerm, which cannot show its messages here", "unsupported");
                return;
            }
        }
        if (reply.IsRefused || !reply.TryGetResult(out var result) || result.ValueKind != JsonValueKind.Object)
        {
            scope.Error(reply.Refusal?.Message ?? "The messages could not be read");
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["processId"] = processId,
            // A peek leaves every message in the mailbox, so what "remains" is what is unread.
            ["unread"] = result.TryGetProperty(older ? "remaining" : "unread", out var n) ? n.Clone() : null,
            ["messages"] = result.TryGetProperty("messages", out var m) ? m.Clone() : null,
        });
    }

    /// <summary>Longest badge key relayed; the daemon holds the real rule (<c>ProcessBadges</c>).</summary>
    private const int MaxBadgeKeyChars = 64;

    /// <summary>
    /// The user clicked one of a terminal's status badges. Relayed to the daemon that holds the terminal,
    /// as the window (<c>window: true</c>) — only a window may press a badge — and the daemon delivers it
    /// to the terminal as a <c>process.badgeClicked</c> event. The daemon's refusal reason passes through.
    /// </summary>
    private async Task HandlePressBadgeAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        var scope = ReplyScope.ForMethod(_sender, "process:press-badge", ids);
        var processId = ProcessIdOf(payload);
        var key = payload.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String
            && k.GetString() is { Length: > 0 and <= MaxBadgeKeyChars } s ? s : null;
        if (processId is null || key is null)
        {
            scope.Error("Missing 'processId' or 'key'", "bad-request");
            return;
        }

        var reply = await _pipeline.SendAsync(sessionManagerId, "process.pressBadge",
            Window.Into(new Dictionary<string, object?> { ["processId"] = processId, ["key"] = key }), scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            var refusal = reply.Refusal!;
            if (refusal.Code == -32601)
            {
                scope.Error("This host does not support badges yet", "unsupported");
                return;
            }
            var reason = refusal.Data is { ValueKind: JsonValueKind.Object } data
                && data.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String
                && r.GetString() is { Length: > 0 and <= 32 } why ? why : null;
            scope.Error(refusal.Message ?? "process.pressBadge failed", reason);
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["processId"] = processId, ["key"] = key, ["delivered"] = true,
        });
    }

    /// <summary>Allowlisted <c>process:queue:error</c> text for a queue op the host did not answer.</summary>
    internal const string QueueFailedError = "The queue could not be changed.";

    /// <summary>The longest prompt relayed; the daemon holds the real bound (<c>ChatQueueService.MaxTextChars</c>).</summary>
    private const int MaxQueueTextChars = 100_000;

    /// <summary>
    /// One op on a <c>/claude</c> chat's prompt queue — the window passes the fact (<c>op</c>, <c>text</c>, <c>itemId</c>),
    /// the daemon decides what is sent and when (design §6.1). Answered <c>process:queue:result</c> with the queue, or
    /// <c>process:queue:error</c>; later changes arrive as <c>process:queue</c> notifications.
    /// </summary>
    private async Task HandleQueueAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        var scope = ReplyScope.ForMethod(_sender, "process:queue", ids);
        var processId = ProcessIdOf(payload);
        var op = JsonPayload.String(payload, "op") is { Length: > 0 and <= 32 } o ? o : null;
        if (processId is null || op is null)
        {
            scope.Error("process:queue needs a processId and an op", "bad-request");
            return;
        }
        var args = new Dictionary<string, object?> { ["processId"] = processId, ["op"] = op };
        if (JsonPayload.String(payload, "text") is { } text)
        {
            if (text.Length > MaxQueueTextChars)
            {
                scope.Error($"A queued prompt is limited to {MaxQueueTextChars} characters.", "bad-request");
                return;
            }
            args["text"] = text;
        }
        if (JsonPayload.String(payload, "itemId") is { Length: > 0 and <= 64 } itemId) args["itemId"] = itemId;

        var reply = await _pipeline.SendAsync(sessionManagerId, "process.queue", args, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            // The daemon's refusal is composed for the user (ChatQueueRefusedException, allowlisted there); a host
            // that predates the queue does not know the method.
            scope.Error(reply.Refusal!.Code == -32601 ? "This host does not keep a prompt queue yet"
                : reply.Refusal.Message ?? QueueFailedError);
            return;
        }
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal) { ["processId"] = processId };
        if (reply.TryGetResult(out var result) && result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("queue", out var queue))
            fields["queue"] = queue.Clone();
        scope.Result(fields);
    }

    /// <summary>Allowlisted <c>process:handover:error</c> text for a handover the host did not answer.</summary>
    internal const string HandoverFailedError = "The chat could not be handed over.";

    /// <summary>
    /// A <c>/claude</c> chat to a terminal and back (design §4.5, D8): the window passes the intent (<c>to</c>, and
    /// <c>confirmStop</c> once the user confirmed stopping a running turn); the daemon runs the whole sequence and decides
    /// what may happen. Answered <c>process:handover:result</c> with the handover (and, coming back, the new chat's
    /// process), or <c>process:handover:error</c> carrying the daemon's reason as <c>code</c>.
    /// </summary>
    private async Task HandleHandoverAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        var scope = ReplyScope.ForMethod(_sender, "process:handover", ids);
        var processId = ProcessIdOf(payload);
        var to = JsonPayload.String(payload, "to") is "terminal" or "chat" ? JsonPayload.String(payload, "to") : null;
        if (processId is null || to is null)
        {
            scope.Error("process:handover needs a processId and to: terminal or chat", "bad-request");
            return;
        }
        var args = new Dictionary<string, object?> { ["processId"] = processId, ["to"] = to };
        if (payload.TryGetProperty("confirmStop", out var confirm) && confirm.ValueKind == JsonValueKind.True) args["confirmStop"] = true;
        if (IntOf(payload, "cols") is { } cols) args["cols"] = cols;
        if (IntOf(payload, "rows") is { } rows) args["rows"] = rows;

        var reply = await _pipeline.SendAsync(sessionManagerId, "process.handover", args, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            // The daemon's refusals are composed for the user (ProcessRpcHandler.ClaudeTerminal); its reason is what the
            // window acts on (a running turn asks to confirm the Stop). A host that predates D8 does not know the method.
            scope.Error(reply.Refusal!.Code == -32601 ? "This host cannot hand a chat over to a terminal yet"
                : reply.Refusal.Message ?? HandoverFailedError, BridgeRefusals.DataString(reply.Refusal, "reason"));
            return;
        }
        if (!reply.TryGetResult(out var result) || result.ValueKind != JsonValueKind.Object)
        {
            scope.Error(BridgeRefusals.NoResult("process.handover"));
            return;
        }
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal) { ["processId"] = processId, ["sessionManagerId"] = sessionManagerId };
        foreach (var name in new[] { "handover", "chatProcessId", "sessionId", "cwd" })
            if (result.TryGetProperty(name, out var value)) fields[name] = value.Clone();
        scope.Result(fields);
    }

    /// <summary>
    /// <c>claudeconv:list {cwd, query?, cursor?, limit?, here?}</c> → <c>claudeconv.list</c> on the chat's host: a page of the Claude Code
    /// conversations of that folder's project. Answered with the host's page as it is. Cancellable: a new search replaces the last.
    /// </summary>
    private async Task HandleClaudeConversationsAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var scope = ReplyScope.ForMethod(_sender, "claudeconv:list", ids);
        if (JsonPayload.String(payload, "cwd") is not { Length: > 0 } cwd)
        {
            scope.Error("Missing required 'cwd' parameter");
            return;
        }
        var asked = Fields(("cwd", cwd), ("query", JsonPayload.String(payload, "query")),
            ("cursor", JsonPayload.String(payload, "cursor")), ("limit", IntOf(payload, "limit")),
            ("here", JsonPayload.True(payload, "here")));
        var reply = await _pipeline.SendAsync(SessionManagerIdOf(ids), ClaudeConversationMethods.List, asked, scope, GuiRequestCancellation.Token);
        if (reply.Answered) return;
        RelayClaudeReply(reply, scope, "This host cannot list its Claude conversations yet", "The conversations could not be read.");
    }

    /// <summary>
    /// <c>claudeconv:preview {id}</c> and <c>claudeconv:rename {id, cwd, name?}</c> → the same on the chat's host, about one of its
    /// conversations.
    /// </summary>
    private async Task HandleClaudeConversationAsync(JsonElement payload, string message, string method, string unknownToHost, string failed)
    {
        var ids = RequestIds.From(payload);
        var scope = ReplyScope.ForMethod(_sender, message, ids);
        if (JsonPayload.String(payload, "id") is not { Length: > 0 } id)
        {
            scope.Error("Missing required 'id' parameter");
            return;
        }
        var asked = Fields(("id", id), ("cwd", JsonPayload.String(payload, "cwd")), ("name", JsonPayload.String(payload, "name")));
        var reply = await _pipeline.SendAsync(SessionManagerIdOf(ids), method, asked, scope);
        if (!reply.Answered) RelayClaudeReply(reply, scope, unknownToHost, failed);
    }

    /// <summary>
    /// <c>process:claude-resume {sessionId, cwd, command, args, folder?}</c> → <c>process.claudeResume</c>: opens a conversation of
    /// that folder's project in a chat. Answered with the host's status (<c>resumed</c>, <c>elsewhere</c>, <c>folder-gone</c>), or an
    /// error carrying its reason as <c>code</c>.
    /// </summary>
    private async Task HandleClaudeResumeAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = SessionManagerIdOf(ids);
        var scope = ReplyScope.ForMethod(_sender, "process:claude-resume", ids);
        // sessionId is the window's word for a session manager on some messages, so the conversation has its own name here.
        if (JsonPayload.String(payload, "conversationId") is not { Length: > 0 } conversation
            || JsonPayload.String(payload, "cwd") is not { Length: > 0 } cwd
            || JsonPayload.String(payload, "command") is not { Length: > 0 } command
            || !payload.TryGetProperty("args", out var args) || args.ValueKind != JsonValueKind.Array)
        {
            scope.Error("process:claude-resume needs a conversationId, cwd, command and args", "bad-request");
            return;
        }
        var reply = await _pipeline.SendAsync(sessionManagerId, "process.claudeResume",
            Fields(("sessionManagerId", sessionManagerId), ("sessionId", conversation), ("cwd", cwd), ("command", command),
                ("args", args.Clone()), ("folder", JsonPayload.String(payload, "folder"))), scope);
        if (reply.Answered) return;
        RelayClaudeReply(reply, scope, "This host cannot resume a conversation from the list yet", "The conversation could not be resumed.");
    }

    /// <summary>The host's answer as it is, or its refusal in its own words with the reason the window acts on.</summary>
    private static void RelayClaudeReply(BridgeReply reply, ReplyScope scope, string unknownToHost, string failed)
    {
        if (reply.IsRefused)
            scope.Error(reply.Refusal!.Code == JsonRpcProtocol.MethodNotFound ? unknownToHost : reply.Refusal.Message ?? failed,
                BridgeRefusals.DataString(reply.Refusal, "reason"));
        else if (!reply.TryGetResult(out var result) || result.ValueKind != JsonValueKind.Object)
            scope.Error(failed);
        else
        {
            var fields = MessageSenderReplyExtensions.Flatten(result);
            if (fields.Remove("sessionId", out var conversation)) fields["conversationId"] = conversation;
            scope.Result(fields);
        }
    }

    private static Dictionary<string, object?> Fields(params (string Name, object? Value)[] fields)
    {
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in fields)
            if (value is not null) dict[name] = value;
        return dict;
    }

    /// <summary>
    /// Wires bridge notification forwarding. Called once after the bridge is available.
    /// Translates server-side process.* notifications to frontend process:* messages.
    /// </summary>
    public void WireIfNeeded(ISessionBridge bridge) => _notificationRouter.WireIfNeeded(bridge, sessionManagerId: null);

    /// <summary>How many bridges this handler forwards notifications from (diagnostics).</summary>
    internal int WiredBridgeCount => _notificationRouter.WiredBridgeCount;

    /// <summary>
    /// Wires bridge notification forwarding with an associated <paramref name="sessionManagerId"/>
    /// for DESIGN-1a correlation tuple injection. Every process:output / process:exited
    /// forwarded from this bridge will carry <c>sessionId = sessionManagerId</c>.
    /// </summary>
    public void WireIfNeeded(ISessionBridge bridge, string? sessionManagerId) =>
        _notificationRouter.WireIfNeeded(bridge, sessionManagerId);

    public void Dispose() => _notificationRouter.Dispose();
}
