using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Layout;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Services.Diagnostics;
using BeagleTerm.Store;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Routes sm:* frontend messages through the session bridge to the SessionServer.
/// Each sm:* message maps to the corresponding sm.* JSON-RPC method on the server.
/// Notifications from the server (sm.output, sm.object, sm.error, sm.complete)
/// are forwarded back to the frontend as sm:output, sm:object, sm:error, sm:complete.
///
/// <para>
/// This class owns what is shared — the session-manager registry, the notification router, the
/// <see cref="BridgeRequestPipeline"/> — and the execution routes (<c>sm:exec</c>,
/// <c>sm:cancel</c>, <c>sm:disconnect</c>). The connect path (<see cref="SmConnectHandler"/>),
/// the reconnect controls (<see cref="SmReconnectHandler"/>) and the read-only relays
/// (<see cref="SmQueryRelay"/>) are their own classes, registered through this one so the
/// composition root and its tests see one sm:* handler.
/// </para>
/// </summary>
internal sealed class SmHandler : IMessageHandler, IDisposable
{
    private readonly MessageSender _sender;
    private readonly SessionTransportRegistry _registry;
    private readonly BridgeRequestPipeline _pipeline;
    private readonly SmConnectHandler _connect;
    private readonly SmReconnectHandler _reconnect;
    private readonly SmQueryRelay _queries;
    private readonly StoredEnhancedRules _enhancedRules;
    private readonly PsRemoteSessionsRelay _remoteSessions;
    private readonly ShutdownRelay _shutdowns;

    /// <summary>
    /// Forwards server-side sm.* notifications to frontend sm:* messages.
    /// </summary>
    private readonly BridgeNotificationRouter _notificationRouter;

    public SmHandler(MessageSender sender, ISessionBridgeManager localBridgeManager,
        ITransportResolver transportResolver, SessionTransportRegistry? registry = null,
        SessionStore? store = null)
    {
        _sender = sender;
        _registry = registry ?? new SessionTransportRegistry();
        var routes = new SessionManagerBridgeResolver(localBridgeManager, transportResolver, _registry);
        _notificationRouter = new BridgeNotificationRouter(sender, new Dictionary<string, string>
        {
            ["sm.output"] = "sm:output",
            ["sm.outputs"] = "sm:outputs",
            ["sm.object"] = "sm:object",
            ["sm.objects"] = "sm:objects",
            ["sm.error"] = "sm:exec:error",
            ["sm.complete"] = "sm:complete",
            // A program of a running command needs a terminal: the daemon opened one as a process of this
            // session ({ sessionId, executionId, processId }) and the command's block attaches to it inline.
            ["sm.terminal"] = "sm:terminal",
            // Finished output of a session was cleared, by any window: { sessionId, executionIds, all, running }.
            ["sm.outputCleared"] = "sm:output-cleared",
            // A running command asked the user something (Read-Host, Get-Credential, -Confirm): its block draws the
            // question ({ sessionId, executionId, prompt }) and answers with sm:prompt-answer; closed says how it ended.
            ["sm.promptOpened"] = "sm:prompt-opened",
            ["sm.promptClosed"] = "sm:prompt-closed",
            // What each stage of an X-rayed pipeline emitted ({ sessionId, executionId, stages, limits }), sent once
            // when the command ends, before its sm.complete.
            ["sm.xray"] = "sm:xray",
            // A psremote:// session's remote link dropped, is coming back, or was lost: the daemon owns
            // that runspace, so it reports the state in the connection vocabulary under the channel's key.
            ["sm.connectionState"] = "connection:stateChanged",
            ["job.discovered"] = "job:discovered",
            ["job.stateChanged"] = "job:stateChanged",
            ["job.removed"] = "job:removed",
            ["job.outputAvailable"] = "job:outputAvailable",
            ["job.seen"] = "job:seen",
            ["filetree.event"] = "filetree:event",
            // Surfaces (docs/features/surfaces.md): a program posted, replaced or closed something to show
            // beside its terminal. Only a client that subscribed with surface.list hears these.
            ["surface.changed"] = "surface:changed",
            ["surface.removed"] = "surface:removed",
            // Reviews: a review panel was archived (answered, dismissed, withdrawn), or old ones left the bounds.
            ["surface.archived"] = "surface:archived",
            ["surface.archiveRemoved"] = "surface:archiveRemoved",
            // Checks (docs/features/checks.md): a build/test/lint run on this host began, found more, or
            // ended. Only a client that subscribed with check.list hears these. The daemon decided it all;
            // the page renders it, and raises the failed run's notification and attention from it.
            ["check.changed"] = "check:changed",
            // Projects (docs/design/left-rail/SPEC.md §6.4): this host's registry gained, changed or lost a
            // project. Only a client that subscribed with project.list hears these.
            ["project.changed"] = "project:changed",
            ["project.removed"] = "project:removed",
            // The backlog (docs/design/backlog/DESIGN.md): this host's queue of agent sessions changed. Only a client
            // that subscribed with backlog.list hears these.
            ["backlog.changed"] = "backlog:changed",
            ["backlog.removed"] = "backlog:removed",
            ["backlog.state"] = "backlog:state",
            ["backlog.sources"] = "backlog:sources",
            // What a finished backlog item shows for itself changed: { proof }, to every window.
            ["proof.changed"] = "proof:changed",
            // notice. Only a client that subscribed with notice.list hears these.
            ["notice.changed"] = "notice:changed",
            ["notice.removed"] = "notice:removed",
            // Everything posted to the user (notices and questions alike). Only a client that subscribed with
            // post.list hears these; an older page subscribes with notice.list and hears the notice:* pair.
            ["post.changed"] = "post:changed",
            ["post.removed"] = "post:removed",
            // What the user gave for a host that is away, whole after each change (GivenMessageHandler).
            ["delivery.givenChanged"] = "delivery:givenChanged",
            // Status-bar items (docs/features/status-items.md): this host's whole list, after any change. Only a client
            // that subscribed with status.list hears it.
            ["status.changed"] = "status:changed",
            // UI actions (docs/features/ui-actions.md): the host's whole list after a change (to subscribers), and a run's
            // result, sent by the daemon to the one window the run belongs to.
            ["action.changed"] = "action:changed",
            ["action.resulted"] = "action:resulted",
            // Somebody proposed a rebase in some repository of the host; an open history view looks again.
            [GitCapabilityMethods.HistoryProposed] = "git:historyProposed",
            // The daemon announcing its own deliberate stop (`server.shutdown` → a
            // `server.shuttingDown` broadcast to every attached client, carrying
            // { reason, instanceId, pid }). Nothing consumed it before, so a `tman stop-daemon`,
            // an install or an explicit replace surfaced only as a health-watchdog timeout —
            // a generic disconnect with no cause, indistinguishable from a crash or a dropped
            // network. Routed on this path deliberately: BridgeNotificationRouter injects the
            // bridge's sessionManagerId as `sessionId` (DESIGN-1a), which is what makes the
            // notice attributable when a GUI is attached to two hosts. A daemon that stopped
            // because it was told to is NOT something a retry fixes, so the frontend renders it
            // distinctly from a restart casualty (lib/stores/interruptions.svelte.ts).
            ["server.shuttingDown"] = "sm:daemon-stopped",
            // A stop or replace of the daemon is PENDING: every terminal on the host was warned, and the window shows one
            // host-level alert with a countdown and the three choices (Shutdown/ShutdownPlanner). `update:true` repeats
            // the plan when a terminal's readiness changed; cancelled and proceeding end it.
            ["server.shutdownPending"] = "sm:shutdown-pending",
            ["server.shutdownCancelled"] = "sm:shutdown-cancelled",
            ["server.shutdownProceeding"] = "sm:shutdown-proceeding",
            // The daemon refused a NOTIFICATION for lack of room (its request answer for a
            // refused request is an error reply; a notification has no id to answer). The
            // payload names the method that was dropped, so the toast can say what was lost
            // instead of the loss passing in silence.
        },
        // About the host, so every tab on it is told — not whichever connected first. A surface is
        // the daemon's, not one manager's: with two tabs on a host the bridge is ambiguous, nothing was
        // injected, and the page dropped every surface frame for naming no host — an interview asked
        // from a tile never drew. Each tab's copy is kept; the page shows one (surfaces.svelte.ts).
        hostWideMethods: new HashSet<string> { "server.shuttingDown", "server.shutdownPending", "server.shutdownCancelled", "server.shutdownProceeding", "surface.changed", "surface.removed", "surface.archived", "surface.archiveRemoved", "check.changed", "project.changed", "project.removed", "backlog.changed", "backlog.removed", "backlog.state", "backlog.sources", "proof.changed", "notice.changed", "notice.removed", "post.changed", "post.removed", "delivery.givenChanged", "status.changed", "action.changed", "action.resulted", GitCapabilityMethods.HistoryProposed },
        isLive: id => _registry.TryGet(id, out _),
        registry: _registry);

        Action<ISessionBridge, string?> wire = (bridge, sessionManagerId) =>
        {
            WireIfNeeded(bridge, sessionManagerId);
            // Every connect, reconnect and re-acquired bridge passes here with its session manager
            // already registered, so this is where a host learns its secrets (SecretBroker).
            if (BridgeConnected is { } connected && sessionManagerId is not null
                && _registry.TryGet(sessionManagerId, out var config))
                connected(bridge, config);
        };
        _pipeline = new BridgeRequestPipeline(routes, wire, nameof(SmHandler));
        _connect = new SmConnectHandler(sender, transportResolver, _registry, routes, store, wire);
        _reconnect = new SmReconnectHandler(sender, transportResolver, _registry, wire, _pipeline);
        _enhancedRules = new StoredEnhancedRules(store);
        _queries = new SmQueryRelay(sender, _registry, _pipeline, NameEndingAsync, _enhancedRules);
        _remoteSessions = new PsRemoteSessionsRelay(sender, _pipeline);
        _shutdowns = new ShutdownRelay(sender, _pipeline);
    }

    /// <summary>
    /// The default session manager ID, available after the first sm:connect succeeds.
    /// Null until a connection has been established.
    /// </summary>
    public string? DefaultSessionManagerId => _registry.DefaultSessionManagerId;

    /// <summary>Test seam: see <see cref="SmReconnectHandler.TrackedReconnect"/>.</summary>
    internal CancellationTokenSource? TrackedReconnect(string sessionManagerId)
        => _reconnect.TrackedReconnect(sessionManagerId);

    /// <summary>See <see cref="SmConnectHandler.DeadBridgeReconnectWait"/>.</summary>
    internal TimeSpan DeadBridgeReconnectWait
    {
        get => _connect.DeadBridgeReconnectWait;
        set => _connect.DeadBridgeReconnectWait = value;
    }

    /// <summary>See <see cref="SmConnectHandler.Window"/>.</summary>
    public WindowDeclaration Window { init => _connect.Window = value; }

    /// <summary>See <see cref="SmConnectHandler.StartMosh"/>.</summary>
    internal Func<MoshTransportConfig, string?, IProgress<ConnectionProgress>?, CancellationToken, Task<BeagleTerm.Mosh.MoshStart>> StartMosh { set => _connect.StartMosh = value; }

    /// <summary>See <see cref="SmConnectHandler.AskAgainEvery"/>.</summary>
    internal TimeSpan AskAgainEvery { set => _connect.AskAgainEvery = value; }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        _connect.Register(register);
        register("sm:exec", HandleSmExecAsync);
        register("sm:cancel", HandleSmCancelAsync);
        register("sm:prompt-answer", HandleSmPromptAnswerAsync);
        register("sm:list-prompts", HandleSmListPromptsAsync);
        register("sm:disconnect", HandleSmDisconnectAsync);
        // sm:get-env and sm:reconcile are gone: no frontend sent either, only their own unit
        // tests did (.claude/rules/message-naming.md, dead messages). The daemon-side
        // sm.get-env / sm.reconcile RPCs are untouched — this removes the GUI relay, not the
        // capability.
        _queries.Register(register);
        _reconnect.Register(register);
        _remoteSessions.Register(register);
        _shutdowns.Register(register);
    }

    // Kept as SmHandler members for their callers outside this split; BridgeRefusals owns them.
    internal static string NoResult(string rpcMethod) => BridgeRefusals.NoResult(rpcMethod);
    internal const string SessionManagerGoneCode = BridgeRefusals.SessionManagerGoneCode;
    internal static bool IsSessionManagerGone(JsonRpcError? error) => BridgeRefusals.IsSessionManagerGone(error);
    internal static string? DaemonInstanceId(JsonElement result) => BridgeRefusals.DaemonInstanceId(result);

    /// <summary>
    /// The session manager a request addresses: the one it names, else the default. Accepts the
    /// historical <c>sessionId</c> spelling through <see cref="RequestIds.RoutingSessionId"/>, as
    /// <c>docs/api/messages.md</c> promises — reading only <c>sessionManagerId</c> silently ran
    /// a request that named its session against the default manager.
    /// </summary>
    private string? ResolveSessionManagerId(RequestIds ids)
        => ids.RoutingSessionId ?? _registry.DefaultSessionManagerId;

    /// <summary>
    /// A command names the session manager its tab is bound to, and the tab's badge names that manager's host. A
    /// manager this backend no longer knows (retired after its daemon said it does not hold it, or replaced with its
    /// daemon) must not reach the LOCAL route, which is where <see cref="SessionManagerBridgeResolver.RouteFor"/> sends
    /// an unknown id: an SSH tab's <c>cd /tmp; Get-Location</c> then ran on this computer and printed <c>C:\tmp</c>
    /// under a badge that still named the host. Spawn, input and resize already refused it; exec did not.
    ///
    /// <para>
    /// It is answered <c>session-manager-gone</c>, the refusal the page recovers from by itself: it reconnects the
    /// tab under its own session key (on the tab's own host, from its source) and sends the command again, once.
    /// Nothing ran, so sending it again is safe. A local manager this backend forgot in a restart takes the same
    /// path: the reconnect reattaches the runspace the local daemon still holds.
    /// </para>
    /// </summary>
    /// <returns>True when the request was answered here.</returns>
    private bool RefuseUnknownForCommand(string? sessionManagerId, ReplyScope scope)
    {
        if (string.IsNullOrEmpty(sessionManagerId)) return false;
        var route = _pipeline.RouteFor(sessionManagerId);
        if (route.IsKnown) return false;
        DiagnosticLog.Log($"[SmHandler] refused exec: session manager {sessionManagerId} is not registered"
            + (route.RetiredWithDaemon is not null ? " (retired with its daemon)" : "") + "; the tab reconnects and sends it again");
        scope.Error("The session this tab ran on has ended; reconnecting", BridgeRefusals.SessionManagerGoneCode);
        return true;
    }

    /// <summary>
    /// An <c>sm:exec</c>'s failures go to <c>sm:exec:error</c> — the event the pending execution
    /// listens on, and the one the daemon's own <c>sm.error</c> notification maps to — with its
    /// <c>{ executionId, sessionId, error }</c> shape (<c>sessionId</c> here IS the session-manager
    /// id: the historical spelling the execution store keys on). Without an execution id there is
    /// no pending execution to fail, and the request falls back to <c>sm:error</c>.
    /// </summary>
    private ReplyScope ExecScope(RequestIds ids, string? sessionManagerId)
        => ids.ExecutionId is not null
            ? ReplyScope.On(_sender, "sm:exec:error", ids).WithErrorContext("sessionId", sessionManagerId)
            : ReplyScope.On(_sender, "sm:error", ids).WithErrorContext("sessionManagerId", sessionManagerId);

    private async Task HandleSmExecAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ResolveSessionManagerId(ids);
        // Bridge failures before the request is even validated still reach the pending execution.
        var scope = ReplyScope.On(_sender, "sm:exec:error", ids).WithErrorContext("sessionId", sessionManagerId);
        if (RefuseUnknownForCommand(sessionManagerId, scope)) return;
        var bridge = await _pipeline.AcquireAsync(sessionManagerId, scope);
        if (bridge is null) return;

        var command = payload.TryGetProperty("command", out var cmdEl)
            ? cmdEl.GetString() : null;
        var executionId = ids.ExecutionId;
        var cwd = payload.TryGetProperty("cwd", out var cwdEl)
            ? cwdEl.GetString() : null;
        var bashMode = !payload.TryGetProperty("bashMode", out var bashEl)
            || bashEl.ValueKind != JsonValueKind.False;

        if (string.IsNullOrEmpty(command))
        {
            // Without an executionId there is no pending execution to fail, so the request
            // itself is what gets the answer.
            ExecScope(ids, sessionManagerId).Error("Missing required 'command' parameter");
            return;
        }

        // Clearing the screen is a VIEW action, not something to run in the session.
        // TerminalExecutionHandler's legacy `execute` route had an identical branch, but
        // execution moved to this session-manager path (that route is gone now), so `cls`
        // was being executed for real — Clear-Host then reached a PowerShell host with no
        // console and threw
        // "Exception setting CursorPosition: ... does not support user interaction",
        // leaving the error on screen and clearing nothing.
        // Only a clear typed alone: one inside a chain (`clear && htop`) runs in the session, where its
        // program gets the command's terminal (SessionHostTerminal) like any other that needs one.
        if (CommandAliasResolver.IsClearCommand(command))
        {
            // The execution id names the process that asked; the manager id alone does not — a PTY
            // tile, a tmux pane or a moved terminal rides the manager of the tab it was born in, and
            // the page cleared whichever process with that manager it found first.
            _sender.Send("terminal:clear", new { sessionId = sessionManagerId, executionId });
            if (executionId is not null)
            {
                // Close out the pending execution the frontend optimistically created, or the
                // input stays spinning forever waiting for a completion that never comes.
                _sender.Send("sm:exec:complete", new { sessionId = sessionManagerId, executionId, exitCode = 0 });
            }
            return;
        }

        // Trace execution start (before RPC dispatch). Zero-cost when routing disabled.
        if (BeagleTrace.IsEnabled(BeagleTrace.Category.Routing))
        {
            BeagleTrace.Emit(BeagleTrace.Category.Routing, "sm_execute_start", new
            {
                sessionId = sessionManagerId,
                executionId,
                commandLength = command.Length,
            });
        }

        var rpcParams = new Dictionary<string, object?> { ["command"] = command };
        if (sessionManagerId is not null) rpcParams["sessionId"] = sessionManagerId;
        if (cwd is not null) rpcParams["cwd"] = cwd;
        rpcParams["bashMode"] = bashMode;
        // This GUI reads rows in batches (sm.objects → sm:objects); a daemon that does not know the flag ignores it
        // and sends sm.object per row, which is still forwarded.
        rpcParams["objectBatches"] = true;
        // Its info panels ask for the members a listing does not show (ListingRows, sm.grid.details), so file rows come
        // without them; an older daemon ignores this too and sends whole rows.
        rpcParams["rows"] = ListingRows.Listing;
        // And its text in batches (sm.outputs → sm:outputs, OutputLineBatch); likewise ignored by an older daemon.
        rpcParams["outputBatches"] = true;
        // This window draws a command's prompts in its block and answers them (sm.promptOpened → sm:prompt-opened,
        // sm:prompt-answer → sm.promptAnswer). A daemon that does not know the flag ignores it; one that does fails the
        // prompts of any caller that did not send it, rather than leave them waiting for nobody.
        rpcParams["prompts"] = true;
        // The page asks for the pipeline X-ray (sm.xray → sm:xray) unless the user switched it off.
        if (payload.TryGetProperty("xray", out var xrayEl) && xrayEl.ValueKind == JsonValueKind.True) rpcParams["xray"] = true;
        // A CLI command's place in the CLI's order (desktop:consoleAccept): the machine's daemon keeps it on the
        // command's history entry. This hop only carries it.
        if (payload.TryGetProperty("consoleSeq", out var seqEl) && seqEl.ValueKind == JsonValueKind.Number
            && seqEl.TryGetInt64(out var consoleSeq) && consoleSeq > 0) rpcParams["consoleSeq"] = consoleSeq;
        if (JsonPayload.String(payload, "acceptId") is { Length: > 0 and <= 128 } acceptId) rpcParams["acceptId"] = acceptId;
        // The user answered Start to "Last cd failed. Start it here anyway?" (sm:exec:confirm): the daemon starts the
        // program without asking again. This hop only carries it.
        if (payload.TryGetProperty("launchConfirmed", out var confirmedEl) && confirmedEl.ValueKind == JsonValueKind.True)
            rpcParams["launchConfirmed"] = true;
        // A line typed in the command bar: the host decides whether one of the user's rules takes it, and what it then runs.
        if (_enhancedRules.ForExec(payload) is { } enhance) rpcParams["enhance"] = enhance;

        // `routePty: true` — the caller has not decided whether this command needs a terminal and
        // wants it decided here, in the same request (see ExecRouteAsync). Without it the command
        // is executed, as it always was.
        var routePty = payload.TryGetProperty("routePty", out var routeEl) && routeEl.ValueKind == JsonValueKind.True;
        BridgeReply reply;
        if (routePty)
        {
            var routed = await ExecRouteAsync(bridge, command, sessionManagerId, rpcParams, scope);
            if (routed is not { } r) return;
            reply = r;
        }
        else
        {
            reply = await _pipeline.CallAsync(bridge, "sm.exec", rpcParams, scope);
        }
        if (reply.Answered) return;

        if (BeagleTrace.IsEnabled(BeagleTrace.Category.Routing))
        {
            BeagleTrace.Emit(BeagleTrace.Category.Routing, "sm_execute_result", new
            {
                sessionId = sessionManagerId,
                executionId,
                isError = reply.IsRefused,
                errorMessage = reply.Refusal?.Message,
            });
        }

        if (reply.IsRefused)
        {
            // See BridgeRefusals.IsSessionManagerGone: the one refusal the frontend recovers from
            // by itself.
            scope.Error(reply.Refusal!.Message ?? "sm.exec failed",
                BridgeRefusals.IsSessionManagerGone(reply.Refusal) ? BridgeRefusals.SessionManagerGoneCode : null);
            return;
        }

        if (!reply.TryGetResult(out var result))
        {
            // The pending execution would otherwise spin forever.
            scope.Error(BridgeRefusals.NoResult("sm.exec"));
            return;
        }

        // The host decided the command needs a terminal and did not run it: say so, with what to
        // spawn, and let the caller spawn it exactly as it spawns any PTY.
        if (result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("route", out var routeResult)
            && routeResult.ValueKind == JsonValueKind.String
            && routeResult.GetString() == PtyRoute)
        {
            var resolved = result.TryGetProperty("resolvedCommand", out var resolvedEl)
                && resolvedEl.ValueKind == JsonValueKind.String ? resolvedEl.GetString() : null;
            // The line a bash history reference expanded to (`!!` → `vim notes`): the block shows what ran.
            var expandedCommand = result.TryGetProperty("expandedCommand", out var expandedEl)
                && expandedEl.ValueKind == JsonValueKind.String ? expandedEl.GetString() : null;
            ReplyRoutedToPty(scope, sessionManagerId, executionId, resolved, LaunchArgv.From(result), expandedCommand,
                result.TryGetProperty("enhanced", out var enhancedEl) && enhancedEl.ValueKind == JsonValueKind.Object ? enhancedEl.Clone() : null);
            return;
        }

        // The host decided the user must be asked before this program starts (LaunchAfterFailedCd: right after a
        // folder change that left the shell where it was). Nothing ran; the window asks and resends with
        // `launchConfirmed` on Start.
        if (result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("route", out var confirmRoute)
            && confirmRoute.ValueKind == JsonValueKind.String
            && confirmRoute.GetString() == ConfirmRoute)
        {
            ReplyLaunchConfirm(scope, sessionManagerId, executionId,
                result.TryGetProperty("confirm", out var confirmEl) ? confirmEl : default);
            return;
        }

        // Server returns { sessionId, executionId } then streams notifications.
        // Inject the client-assigned pending id so the frontend can route output
        // to the correct process even when multiple tabs share the same session manager.
        // The daemon's own sessionId/executionId stay (MergeInto never overwrites); the
        // request's correlation id is added so a correlated sm:exec settles on its start.
        var started = MessageSenderReplyExtensions.Flatten(result);
        if (executionId is not null)
            started["clientExecutionId"] = executionId;
        scope.ResultAs("sm:exec:started", started);
    }

    private const string PtyRoute = "pty";
    private const string ConfirmRoute = "confirm";

    /// <summary>
    /// <c>sm:exec:confirm</c>: the command needs a terminal, and the host asks the user before starting it —
    /// <c>reason</c> (<c>after-failed-cd</c>), <c>verb</c> (the folder change typed) and <c>cwd</c> (where the shell
    /// still is, so where the program would start) — for the pending execution named by <c>clientExecutionId</c>.
    /// Relayed, never decided here.
    /// </summary>
    private static void ReplyLaunchConfirm(ReplyScope scope, string? sessionManagerId, string? executionId, JsonElement confirm)
    {
        string? Field(string name) => confirm.ValueKind == JsonValueKind.Object && confirm.TryGetProperty(name, out var el)
            && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["route"] = ConfirmRoute,
            ["reason"] = Field("reason"),
            ["verb"] = Field("verb"),
            ["cwd"] = Field("cwd"),
            ["sessionId"] = sessionManagerId,
        };
        if (executionId is not null) fields["clientExecutionId"] = executionId;
        scope.ResultAs("sm:exec:confirm", fields);
    }

    /// <summary>
    /// The routing half of a <c>routePty</c> exec: one trip to the host for a PowerShell command,
    /// where there used to be two (<c>pty:resolveCommand</c> from the frontend, answered before the
    /// frontend sent <c>sm:exec</c>).
    ///
    /// <list type="bullet">
    /// <item>The static fast path (<see cref="CommandAliasResolver.TryResolveWithoutRunspace"/>)
    /// classifies most commands — cmdlets, aliases, the ps-bash commands, variables, keywords —
    /// with no runspace, so those go straight to <c>sm.exec</c>, which every daemon understands.</item>
    /// <item>Everything else needs Get-Command in the session's runspace: <c>sm.execRouted</c> asks it
    /// and either queues the command or answers <c>route: "pty"</c> without running it.</item>
    /// <item>A daemon older than <c>sm.execRouted</c> answers MethodNotFound and runs nothing; the
    /// routing then takes the separate <c>ps.resolveCommand</c> it always took, followed by
    /// <c>sm.exec</c> — the old two trips, but never a TUI run without a terminal.</item>
    /// </list>
    /// </summary>
    /// <returns>The exec's reply to read; null once the request has been answered here.</returns>
    private async Task<BridgeReply?> ExecRouteAsync(ISessionBridge bridge, string command,
        string? sessionManagerId, Dictionary<string, object?> rpcParams, ReplyScope scope)
    {
        // The typed line does not say what a rule would run instead, so a line that may match one is routed by the host.
        var fast = rpcParams.ContainsKey("enhance") ? null : CommandAliasResolver.TryResolveWithoutRunspace(command);
        if (fast == false)
            return await _pipeline.CallAsync(bridge, "sm.exec", rpcParams, scope);

        var reply = await _pipeline.CallAsync(bridge, "sm.execRouted", rpcParams, scope);
        if (reply.Refusal?.Code != JsonRpcProtocol.MethodNotFound)
            return reply;

        // An older daemon: route first, then exec, as the frontend used to.
        var resolveParams = new Dictionary<string, object?> { ["command"] = command };
        if (sessionManagerId is not null) resolveParams["sessionId"] = sessionManagerId;
        var resolve = await _pipeline.CallAsync(bridge, "ps.resolveCommand", resolveParams, scope);
        if (resolve.Answered) return null;
        if (resolve.IsRefused)
        {
            // Not routable is not runnable: the command is reported, never guessed into a PTY or
            // into PowerShell (either guess masked the ls misroute once).
            scope.Error(resolve.Refusal!.Message ?? "ps.resolveCommand failed");
            return null;
        }
        if (!resolve.TryGetResult(out var resolved)
            || resolved.ValueKind != JsonValueKind.Object
            || !resolved.TryGetProperty("recommendPty", out var recommendEl))
        {
            scope.Error(BridgeRefusals.NoResult("ps.resolveCommand"));
            return null;
        }
        if (recommendEl.ValueKind == JsonValueKind.True)
        {
            var expanded = resolved.TryGetProperty("resolvedCommand", out var expandedEl)
                && expandedEl.ValueKind == JsonValueKind.String ? expandedEl.GetString() : null;
            ReplyRoutedToPty(scope, sessionManagerId, scope.Ids.ExecutionId, expanded, LaunchArgv.From(resolved));
            return null;
        }
        return await _pipeline.CallAsync(bridge, "sm.exec", rpcParams, scope);
    }

    /// <summary>
    /// <c>sm:exec:routed</c>: the command was not executed because it needs a terminal. Carries
    /// <c>route: "pty"</c>, the <c>resolvedCommand</c> an alias or wrapper expands to (null when
    /// the typed command is already the executable), the <c>argv</c> the host expanded it to (null
    /// from a daemon that predates it, or for a line that needs a shell), and the pending execution
    /// it answers as <c>clientExecutionId</c> — the same field <c>sm:exec:started</c> names it by.
    /// </summary>
    private static void ReplyRoutedToPty(ReplyScope scope, string? sessionManagerId, string? executionId,
        string? resolvedCommand, string[]? argv, string? expandedCommand = null, JsonElement? enhanced = null)
    {
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["route"] = PtyRoute,
            ["resolvedCommand"] = resolvedCommand,
            ["argv"] = argv,
            ["sessionId"] = sessionManagerId,
        };
        if (expandedCommand is not null) fields["expandedCommand"] = expandedCommand;
        // The rule whose command this is, when it is not the typed one (sm.execRouted `enhanced`).
        if (enhanced is not null) fields["enhanced"] = enhanced;
        if (executionId is not null) fields["clientExecutionId"] = executionId;
        scope.ResultAs("sm:exec:routed", fields);
    }

    /// <summary>
    /// Cancel is how a user gets out of a stuck command, so it is a request with an answer on
    /// every path: <c>sm:cancel:result</c> carrying the daemon's whole answer — <c>cancelled</c>,
    /// <c>executionId</c>, <c>state</c> (<c>queued</c> / <c>running</c> / <c>completed</c> /
    /// <c>not-found</c> / <c>idle</c>), <c>exitCode</c>, and <c>daemonInstanceId</c> on not-found —
    /// plus <c>sessionManagerId</c> and the request's ids, or
    /// <c>sm:cancel:error</c> — an unreachable host, a dead bridge, a refusal, or no result —
    /// both echoing every id the request carried. The execution id is forwarded as sent, whatever
    /// state the execution is in: the daemon owns the distinction between a running and a queued
    /// execution, not this hop.
    /// </summary>
    private async Task HandleSmCancelAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ResolveSessionManagerId(ids);
        var scope = ReplyScope.ForMethod(_sender, "sm:cancel", ids).WithErrorContext("sessionManagerId", sessionManagerId);
        var executionId = ids.ExecutionId;

        if (BeagleTrace.IsEnabled(BeagleTrace.Category.Routing))
        {
            BeagleTrace.Emit(BeagleTrace.Category.Routing, "sm_cancel", new
            {
                sessionId = sessionManagerId,
                executionId,
            });
        }

        var rpcParams = new Dictionary<string, object?>();
        if (sessionManagerId is not null) rpcParams["sessionId"] = sessionManagerId;
        if (executionId is not null) rpcParams["executionId"] = executionId;
        if (payload.TryGetProperty("force", out var forceEl) && forceEl.ValueKind is JsonValueKind.True)
            rpcParams["force"] = true;

        var reply = await _pipeline.SendAsync(sessionManagerId, "sm.cancel", rpcParams, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            scope.Error(reply.Refusal!.Message ?? "sm.cancel failed");
            return;
        }
        if (!reply.TryGetResult(out var result))
        {
            scope.Error(BridgeRefusals.NoResult("sm.cancel"));
            return;
        }

        // Forwarded whole: the state is what tells the frontend whether an sm.complete follows.
        var fields = MessageSenderReplyExtensions.Flatten(result);
        if (sessionManagerId is not null) fields["sessionManagerId"] = sessionManagerId;
        if (executionId is not null && fields.GetValueOrDefault("executionId") is null or JsonElement { ValueKind: JsonValueKind.Null })
            fields["executionId"] = executionId;
        scope.Result(fields);
    }

    /// <summary>
    /// <c>sm:prompt-answer { sessionManagerId, promptId, values? | choices? | cancel? }</c> → <c>sm:prompt-answer:result</c>
    /// or <c>sm:prompt-answer:error</c> (<c>code</c>: the daemon's reason — <c>prompt-gone</c>, <c>not-owner</c>,
    /// <c>invalid</c>). Relayed as sent: the daemon checks the answer against what it asked. The values are never
    /// logged here, and the reply carries none.
    /// </summary>
    private async Task HandleSmPromptAnswerAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ResolveSessionManagerId(ids);
        var scope = ReplyScope.ForMethod(_sender, "sm:prompt-answer", ids).WithErrorContext("sessionManagerId", sessionManagerId);
        var promptId = JsonPayload.String(payload, "promptId");
        if (sessionManagerId is null || promptId is null)
        {
            scope.Error("sessionManagerId and promptId are required", "invalid");
            return;
        }
        var rpcParams = new Dictionary<string, object?> { ["sessionId"] = sessionManagerId, ["promptId"] = promptId };
        if (payload.TryGetProperty("cancel", out var cancelEl) && cancelEl.ValueKind == JsonValueKind.True)
            rpcParams["cancel"] = true;
        if (payload.TryGetProperty("values", out var valuesEl) && valuesEl.ValueKind == JsonValueKind.Object)
            rpcParams["values"] = valuesEl;
        if (payload.TryGetProperty("choices", out var choicesEl) && choicesEl.ValueKind == JsonValueKind.Array)
            rpcParams["choices"] = choicesEl;

        var reply = await _pipeline.SendAsync(sessionManagerId, "sm.promptAnswer", rpcParams, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            var reason = reply.Refusal!.Data is { ValueKind: JsonValueKind.Object } data
                && data.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            scope.Error(reply.Refusal.Message ?? "sm.promptAnswer failed", reason);
            return;
        }
        scope.Result(new Dictionary<string, object?> { ["answered"] = true, ["promptId"] = promptId, ["sessionManagerId"] = sessionManagerId });
    }

    /// <summary>
    /// <c>sm:list-prompts { sessionManagerId }</c> → <c>sm:prompts</c> <c>{ sessionManagerId, prompts }</c>: the prompts
    /// still open on that manager's commands, for a window that reloaded while one waited.
    /// </summary>
    private async Task HandleSmListPromptsAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ResolveSessionManagerId(ids);
        var scope = ReplyScope.On(_sender, "sm:list-prompts:error", ids, resultType: "sm:prompts")
            .WithErrorContext("sessionManagerId", sessionManagerId);
        if (sessionManagerId is null)
        {
            scope.Error("sessionManagerId is required");
            return;
        }
        var reply = await _pipeline.SendAsync(sessionManagerId, "sm.prompts", new Dictionary<string, object?> { ["sessionId"] = sessionManagerId }, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            // An older daemon has no prompts to list: nothing is open there.
            scope.Result(new Dictionary<string, object?> { ["sessionManagerId"] = sessionManagerId, ["prompts"] = Array.Empty<object>() });
            return;
        }
        if (!reply.TryGetResult(out var result))
        {
            scope.Error(BridgeRefusals.NoResult("sm.prompts"));
            return;
        }
        var fields = MessageSenderReplyExtensions.Flatten(result);
        fields.Remove("sessionId");
        fields["sessionManagerId"] = sessionManagerId;
        scope.Result(fields);
    }

    private async Task HandleSmDisconnectAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        // Never the default: a disconnect tears a session down, and an unnamed one used to tear
        // down whichever manager happened to register first — some other tab's work.
        var sessionManagerId = ids.RoutingSessionId;
        var scope = ReplyScope.On(_sender, "sm:error", ids).WithErrorContext("sessionManagerId", sessionManagerId);
        if (sessionManagerId is null)
        {
            scope.Error("sm:disconnect must name the session manager to disconnect");
            return;
        }

        // What the caller ends: the page says only WHICH process (`ending`); what that names is read
        // here from the desktop's layout record by the rule the daemon's own shutdown uses
        // (DesktopStopNames.NamedForProcess) — its daemon terminal, the inline terminals and chats
        // recorded as its own, its shell when it owns it. The daemon then decides what that means
        // for the manager (SessionManagerStopRule). Nothing here sends allProcesses — a window
        // cannot see what other windows show.
        var rpcParams = new Dictionary<string, object?> { ["sessionManagerId"] = sessionManagerId };
        string? terminal = null;
        if (ReadEnding(payload) is { } ending)
        {
            var desktop = await FindEndingDesktopAsync(ending.DesktopId).ConfigureAwait(false);
            var named = NamedForEnding(ending, desktop);
            var row = desktop?.Processes.FirstOrDefault(p => p.Id == ending.ProcessId);
            if (payload.TryGetProperty("keepTerminal", out var keep) && keep.ValueKind is JsonValueKind.True)
            {
                // Detach lets the session go and ends no work, so none is named: not a tile's terminal, not what else it
                // owns, not a console's shell. Only a tile's own idle shell is, or its session outlived the terminal.
                var shell = ending.Type == "pty" ? row?.SessionKey ?? ending.SessionKey ?? ending.ProcessId : null;
                named.RemoveAll(id => id != shell);
            }
            else if (ending.Type == "pty")
                terminal = row?.DaemonProcessId ?? ending.DaemonProcessId ?? ending.ShownDaemonProcessIds?.FirstOrDefault();
            if (named.Count > 0) rpcParams["processIds"] = named;
        }
        var route = _pipeline.RouteFor(sessionManagerId);
        // Its daemon was replaced: the session and its terminal are already gone, as for process:kill, and the new daemon
        // has nothing to say about them. Asking it would report a host that is away as a terminal that may still run.
        if (route.RetiredWithDaemon is not null)
        {
            _registry.Unregister(sessionManagerId);
            scope.ResultAs("sm:disconnected", new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["sessionManagerId"] = sessionManagerId, ["found"] = false
            });
            return;
        }
        var bridge = await _pipeline.AcquireAsync(sessionManagerId, scope);
        if (bridge is null) return;
        var reply = await _pipeline.CallAsync(bridge, "sm.disconnect", rpcParams, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            scope.Error(reply.Refusal!.Message ?? "sm.disconnect failed");
            return;
        }

        // An id this backend does not know was asked on the local daemon. Unless that knew it, the terminal may be on
        // another host, so it is not asked for there: the page, which knows the tile's host, asks that one.
        var unasked = terminal is not null && !route.IsKnown && !FoundIn(reply);
        var terminalKept = terminal is null || unasked ? null : await StopTileTerminalAsync(bridge, terminal);

        // The daemon kept the manager for processes this disconnect did not name — terminals other
        // tiles or windows still show (SessionManagerStopRule). Their routing goes through this
        // registration, so it stays; the daemon ends the manager when they are gone.
        var retained = reply.TryGetResult(out var replyResult)
            && replyResult.ValueKind is JsonValueKind.Object
            && replyResult.TryGetProperty("retained", out var retainedEl)
            && retainedEl.ValueKind is JsonValueKind.True;

        // Success includes { found: false }: the daemon no longer knows the manager (it restarted,
        // or the manager was already stopped). That is the end state a disconnect asks for, so the
        // id is unregistered either way — kept, it stayed listed and emitting state forever.
        if (!retained) _registry.Unregister(sessionManagerId);

        var fields = new Dictionary<string, object?>(StringComparer.Ordinal) { ["sessionManagerId"] = sessionManagerId };
        if (retained)
        {
            fields["retained"] = true;
            if (replyResult.TryGetProperty("shellKept", out var shellKeptEl) && shellKeptEl.ValueKind is JsonValueKind.True)
                fields["shellKept"] = true;
            if (replyResult.TryGetProperty("keptProcessIds", out var keptEl) && keptEl.ValueKind is JsonValueKind.Array)
                fields["keptProcessIds"] = keptEl.Clone();
        }
        if (reply.TryGetResult(out var result)
            && result.ValueKind is JsonValueKind.Object
            && result.TryGetProperty("found", out var foundEl)
            && foundEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            fields["found"] = foundEl.GetBoolean();
        if (terminalKept is not null) fields["terminalKept"] = terminalKept;
        if (unasked) fields["terminalUnasked"] = terminal;
        scope.ResultAs("sm:disconnected", fields);
    }

    private static bool FoundIn(BridgeReply reply) => reply.TryGetResult(out var result)
        && result.ValueKind is JsonValueKind.Object && result.TryGetProperty("found", out var found) && found.ValueKind is JsonValueKind.True;

    /// <summary>
    /// Ends a closed tile's terminal by its id, whichever session runs it. A tile opened on a terminal started elsewhere
    /// (the backlog, a CLI) has a session of its own, and a disconnect ends nothing outside the session it names. Asked
    /// only of the daemon that runs it, so already ended (every other tile's, by the disconnect) is an answer, not a
    /// failure. Null when it is gone, else why it is not.
    /// </summary>
    private static async Task<string?> StopTileTerminalAsync(ISessionBridge bridge, string processId)
    {
        try
        {
            var response = await bridge.SendRequestAsync("sm.stop", new { processId });
            return response.IsError ? response.Error?.Message ?? "Its host refused to end it." : null;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[SmHandler] sm.stop of a closed tile's terminal failed: {ex}");
            return $"Its host did not confirm that it ended: {ErrorSanitizer.ForClient(ex)}";
        }
    }

    /// <summary>Most ids one disconnect forwards; matches the daemon's own bound (StopRequest.MaxNamed).</summary>
    internal const int MaxNamedProcessIds = 1024;

    /// <summary>How long a disconnect waits for the desktop's layout record before naming from the facts alone.</summary>
    internal static readonly TimeSpan EndingDesktopBudget = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Finds a desktop wherever its owner keeps it (the composition root wires the desktop backend).
    /// Null leaves a disconnect naming from the page's facts alone.
    /// </summary>
    internal Func<string, Task<DesktopSnapshot?>>? FindDesktop { get; set; }

    /// <summary>The process an <c>sm:disconnect</c> ends, as the page described it.</summary>
    /// <param name="ShownDaemonProcessIds">
    /// The daemon terminals the page's blocks for this process hold LIVE right now. A fact, not a
    /// decision: an inline terminal's attachment row (and a tile's daemon id on its row) is recorded
    /// after its spawn answers, so a close right after a spawn would otherwise find nothing to name and
    /// leave the terminal running behind a removed process.
    /// </param>
    internal sealed record EndingProcess(string ProcessId, string? DesktopId, string? Type, string? SessionKey,
        string? DaemonProcessId, IReadOnlyList<string>? ShownDaemonProcessIds = null)
    {
        public bool Equals(EndingProcess? other) =>
            other is not null && ProcessId == other.ProcessId && DesktopId == other.DesktopId && Type == other.Type
            && SessionKey == other.SessionKey && DaemonProcessId == other.DaemonProcessId
            && (ShownDaemonProcessIds ?? []).SequenceEqual(other.ShownDaemonProcessIds ?? []);

        public override int GetHashCode() => HashCode.Combine(ProcessId, DesktopId, Type, SessionKey, DaemonProcessId);
    }

    /// <summary>
    /// The page's <c>ending</c>: string fields of 1-512 characters, a process id required. Anything
    /// else reads as absent — a disconnect that names nothing, which the daemon answers by keeping
    /// what it holds (the safe side).
    /// </summary>
    internal static EndingProcess? ReadEnding(JsonElement payload)
    {
        if (payload.ValueKind is not JsonValueKind.Object
            || !payload.TryGetProperty("ending", out var e) || e.ValueKind is not JsonValueKind.Object)
            return null;
        static string? Str(JsonElement o, string name) =>
            o.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.String
            && v.GetString() is { Length: > 0 and <= 512 } s ? s : null;
        if (Str(e, "processId") is not { } id) return null;
        List<string>? shown = null;
        if (e.TryGetProperty("shownDaemonProcessIds", out var arr) && arr.ValueKind is JsonValueKind.Array)
            shown = arr.EnumerateArray()
                .Where(v => v.ValueKind is JsonValueKind.String && v.GetString() is { Length: > 0 and <= 512 })
                .Select(v => v.GetString()!).Distinct(StringComparer.Ordinal).Take(MaxNamedProcessIds).ToList();
        return new EndingProcess(id, Str(e, "desktopId"), Str(e, "type"), Str(e, "sessionKey"), Str(e, "daemonProcessId"),
            shown is { Count: > 0 } ? shown : null);
    }

    /// <summary>
    /// What ending <paramref name="e"/> names (DesktopStopNames.NamedForProcess), read from its
    /// desktop's record: the record's process row wins over the page's facts, which stand in only for
    /// a process the record does not hold (a stub removed before its connect landed). The process's
    /// attachments — the inline terminals it shows — come from the record alone; they are kept after
    /// the process row is removed, so they are found either way. The terminals the page holds live
    /// for this process are added: they are its own whatever the record has caught up with.
    /// </summary>
    internal static List<string> NamedForEnding(EndingProcess e, DesktopSnapshot? desktop)
    {
        var row = desktop?.Processes.FirstOrDefault(p => p.Id == e.ProcessId);
        return (e.ShownDaemonProcessIds ?? [])
            .Concat(DesktopStopNames.NamedForProcess(e.ProcessId, row?.Type ?? e.Type ?? "",
                row?.SessionKey ?? e.SessionKey, row?.DaemonProcessId ?? e.DaemonProcessId, desktop?.Attachments))
            .Distinct(StringComparer.Ordinal)
            .Take(MaxNamedProcessIds).ToList();
    }

    /// <summary>What a request's <c>ending</c> names, or null when it carries no (valid) ending.</summary>
    private async Task<List<string>?> NameEndingAsync(JsonElement payload)
    {
        if (ReadEnding(payload) is not { } ending) return null;
        var desktop = await FindEndingDesktopAsync(ending.DesktopId).ConfigureAwait(false);
        return NamedForEnding(ending, desktop);
    }

    private async Task<DesktopSnapshot?> FindEndingDesktopAsync(string? desktopId)
    {
        if (desktopId is null || FindDesktop is not { } find) return null;
        try
        {
            return await find(desktopId).WaitAsync(EndingDesktopBudget).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Not finding the record narrows the naming to the page's facts; it never widens it.
            DiagnosticLog.Log($"[SmHandler] sm:disconnect could not read desktop {desktopId}: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>
    /// Wires notification forwarding for a bridge without a session manager context.
    /// Prefer <see cref="WireIfNeeded(ISessionBridge,string?)"/> when the session manager ID
    /// is known so that DESIGN-1a correlation tuple injection fires on every notification.
    /// </summary>
    public void WireIfNeeded(ISessionBridge bridge) => _notificationRouter.WireIfNeeded(bridge, sessionManagerId: null);

    /// <summary>
    /// Told of every bridge a session manager is served by, with its config, once it is wired
    /// (docs/design/secrets/SPEC.md §5.2 — the secret broker). Set once, at composition.
    /// </summary>
    public Action<ISessionBridge, TransportConfig>? BridgeConnected { get; set; }

    /// <summary>How many bridges this handler forwards notifications from (diagnostics).</summary>
    internal int WiredBridgeCount => _notificationRouter.WiredBridgeCount;

    /// <summary>
    /// Wires notification forwarding with an associated <paramref name="sessionManagerId"/>.
    /// Every sm:output / sm:object / sm:error / sm:complete forwarded from this bridge will
    /// carry <c>sessionId = sessionManagerId</c> (DESIGN-1a correlation tuple).
    /// </summary>
    public void WireIfNeeded(ISessionBridge bridge, string? sessionManagerId) =>
        _notificationRouter.WireIfNeeded(bridge, sessionManagerId);

    /// <summary>Forwards what is the host's own under its own id (<see cref="HostLinks"/>); null ends that.</summary>
    public void WireHost(ISessionBridge bridge, string? hostId) => _notificationRouter.WireHost(bridge, hostId);

    public void Dispose()
    {
        _connect.Dispose();
        _notificationRouter.Dispose();
    }
}
