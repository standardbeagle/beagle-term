using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The read-only <c>sm:*</c> relays: history, mark-cleared, the process list, completions,
/// tree children and the active-manager list. Each is one RPC to the host that owns the session
/// manager, its answer stamped with the manager and the request's ids. Split out of
/// <see cref="SmHandler"/> so the relays are not interleaved with the connect and execution paths.
/// </summary>
internal sealed class SmQueryRelay : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly SessionTransportRegistry _registry;
    private readonly BridgeRequestPipeline _pipeline;
    private readonly Func<JsonElement, Task<List<string>?>> _nameEnding;
    private readonly StoredEnhancedRules _enhancedRules;

    /// <param name="nameEnding">
    /// What a request's <c>ending</c> facts name (SmHandler's DesktopStopNames path, the one rule
    /// <c>sm:disconnect</c> and the daemon's shutdown use); null when the request carries none.
    /// </param>
    public SmQueryRelay(MessageSender sender, SessionTransportRegistry registry, BridgeRequestPipeline pipeline,
        Func<JsonElement, Task<List<string>?>> nameEnding, StoredEnhancedRules enhancedRules)
    {
        _enhancedRules = enhancedRules;
        _sender = sender;
        _registry = registry;
        _pipeline = pipeline;
        _nameEnding = nameEnding;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("sm:get-history", HandleSmGetHistoryAsync);
        register("sm:clear-output", RelayClearOutputAsync);
        register("sm:merge-shell", RelayMergeShellAsync);
        register("sm:mark-cleared", p => RelayMarkClearedAsync(p, "sm:mark-cleared", "sm.markCleared"));
        // Single outputs: the same mark, naming executions instead of drawing a line.
        register("sm:mark-executions-cleared",
            p => RelayMarkClearedAsync(p, "sm:mark-executions-cleared", "sm.markExecutionsCleared", "executionIds"));
        register("sm:list-processes", HandleSmListProcessesAsync);
        register("sm:completions", HandleSmCompletionsAsync);
        register("sm:children", HandleSmChildrenAsync);
        register("sm:command-help", HandleSmCommandHelpAsync);
        register("sm:grid-select", p => RelayGridAsync(p, "sm:grid-select", "sm.grid.select", "rowIds"));
        register("sm:grid-editable", p => RelayGridAsync(p, "sm:grid-editable", "sm.grid.editable", "rowIds"));
        register("sm:grid-edit-plan", p => RelayGridAsync(p, "sm:grid-edit-plan", "sm.grid.editPlan", "rowId", "property", "value"));
        register("sm:grid-styled", p => RelayGridAsync(p, "sm:grid-styled", "sm.grid.styled", "rowIds", "columns", "stylesheet"));
        register("sm:form-read", p => RelayGridAsync(p, "sm:form-read", "sm.form.read", "command", "line", "positional"));
        register("sm:form-build", p => RelayGridAsync(p, "sm:form-build", "sm.form.build", "command", "set", "values"));
        register("sm:form-explain", p => RelayGridAsync(p, "sm:form-explain", "sm.form.explain", "line"));
        // One step of the command bar's history search (Up with text typed, Ctrl+R), decided on the session's host.
        register("sm:history-search", p => RelayGridAsync(p, "sm:history-search", "sm.historySearch", "mode", "query", "from", "direction", "shown"));
        // Whether a launch that is no command line (/claude, /acp, /x, /tile) is asked about first (LaunchAfterFailedCd).
        register("sm:launch-check", p => RelayGridAsync(p, "sm:launch-check", "sm.launchCheck", "launchConfirmed"));
        // What Enter and the other key would do with the line being typed, and the rules behind it (docs/features/enhanced-commands.md).
        register("sm:enhance-preview", p => RelayAsync(p, "sm:enhance-preview", "sm.enhancePreview", ["command", "bashMode", "cwd"],
            ("enhance", new { rules = _enhancedRules.Text })));
        // The settings page sends the text it is editing, so it is checked before it is stored.
        register("sm:enhance-rules", p => RelayAsync(p, "sm:enhance-rules", "sm.enhanceRules", ["rules"],
            p.TryGetProperty("rules", out _) ? null : ("rules", _enhancedRules.Text)));
        register("sm:list-active", HandleSmListActiveAsync);
    }

    private string? ResolveSessionManagerId(RequestIds ids) => ids.RoutingSessionId ?? _registry.DefaultSessionManagerId;

    /// <summary>A request answered on the historical <c>sm:error</c> channel.</summary>
    private ReplyScope SmScope(RequestIds ids, string? sessionManagerId)
        => ReplyScope.On(_sender, "sm:error", ids).WithErrorContext("sessionManagerId", sessionManagerId);

    /// <summary>A <c>tryRequest</c> request, answered on <c>{method}:error</c>.</summary>
    private ReplyScope MethodScope(string method, RequestIds ids, string? sessionManagerId)
        => ReplyScope.ForMethod(_sender, method, ids).WithErrorContext("sessionManagerId", sessionManagerId);

    private static Dictionary<string, object?> SessionParams(string? sessionManagerId, string name = "sessionId")
    {
        var rpcParams = new Dictionary<string, object?>();
        if (sessionManagerId is not null) rpcParams[name] = sessionManagerId;
        return rpcParams;
    }

    private async Task HandleSmGetHistoryAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ResolveSessionManagerId(ids);
        var scope = SmScope(ids, sessionManagerId);

        var reply = await _pipeline.SendAsync(sessionManagerId, "sm.getHistory", SessionParams(sessionManagerId), scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            scope.Error(reply.Refusal!.Message ?? "sm.getHistory failed");
            return;
        }
        if (!reply.TryGetResult(out var result))
        {
            // The transcript restore subscriber has no timeout by design, so sending nothing left
            // a tab with a blank scrollback and no explanation, forever.
            scope.Error(BridgeRefusals.NoResult("sm.getHistory"));
            return;
        }

        // sessionManagerId is echoed so a caller with several hosts open can tell the replies
        // apart — same contract as sm:processes and acp:sessions. A result without `entries`
        // settles the subscriber with an empty transcript rather than with silence: "this host has
        // no history for you" is an answer; nothing is not.
        scope.ResultAs("sm:history", new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId,
            ["entries"] = result.TryGetProperty("entries", out var entriesEl)
                ? entriesEl.Clone()
                : Array.Empty<object>(),
            // Present only when the daemon seeded this timeline from a previous daemon's
            // transcript: names the cut (throughSeq) so the frontend can mark what came back.
            ["recovered"] = result.TryGetProperty("recovered", out var recoveredEl)
                && recoveredEl.ValueKind == JsonValueKind.Object
                ? recoveredEl.Clone()
                : null,
            // The commands whose output was cleared (sm.clearOutput), for recall; an older daemon sends none.
            ["clearedCommands"] = result.TryGetProperty("clearedCommands", out var commandsEl)
                && commandsEl.ValueKind == JsonValueKind.Array
                ? commandsEl.Clone()
                : Array.Empty<string>(),
            // An older window's last clear (sm.markCleared): executions before it are left out. 0 = none,
            // and an older daemon that does not send it is read as none.
            ["clearedThroughSeq"] = result.TryGetProperty("clearedThroughSeq", out var clearedEl)
                && clearedEl.ValueKind == JsonValueKind.Number && clearedEl.TryGetInt64(out var cleared)
                ? cleared
                : 0L,
            // Outputs cleared one by one (sm.markExecutionsCleared); an older daemon sends none.
            ["clearedExecutionIds"] = result.TryGetProperty("clearedExecutionIds", out var clearedIdsEl)
                && clearedIdsEl.ValueKind == JsonValueKind.Array
                ? clearedIdsEl.Clone()
                : Array.Empty<string>(),
        });
    }

    /// <summary>
    /// The user cleared finished output: its host deletes it (<c>sm.clearOutput</c>), so nothing brings it back. Answers
    /// <c>sm:clear-output:result { removed }</c>. A daemon that predates the clear cannot delete; it is asked for the mark
    /// it does know, which this window's restore leaves out, and the answer says <c>removed: false</c>.
    /// </summary>
    private async Task RelayClearOutputAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ResolveSessionManagerId(ids);
        var scope = MethodScope("sm:clear-output", ids, sessionManagerId);
        var rpcParams = SessionParams(sessionManagerId);
        if (await _nameEnding(payload).ConfigureAwait(false) is { Count: > 0 } named) rpcParams["processIds"] = named;
        var one = payload.TryGetProperty("executionIds", out var executionIds) && executionIds.ValueKind == JsonValueKind.Array;
        if (one) rpcParams["executionIds"] = executionIds.Clone();
        if (payload.TryGetProperty("clearing", out var clearing) && clearing.ValueKind == JsonValueKind.String) rpcParams["clearing"] = clearing.GetString();

        var removed = true;
        var reply = await _pipeline.SendAsync(sessionManagerId, "sm.clearOutput", rpcParams, scope);
        if (reply.IsRefused && reply.Refusal!.Code == JsonRpcProtocol.MethodNotFound)
        {
            removed = false;
            rpcParams.Remove("clearing");
            reply = await _pipeline.SendAsync(sessionManagerId, one ? "sm.markExecutionsCleared" : "sm.markCleared", rpcParams, scope);
        }
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            scope.Error(reply.Refusal!.Message ?? "sm.clearOutput failed");
            return;
        }
        if (!reply.TryGetResult(out _))
        {
            scope.Error(BridgeRefusals.NoResult("sm.clearOutput"));
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId,
            ["removed"] = removed,
        });
    }

    /// <summary>
    /// A console's spare shell is merged into its shell on the same machine and ended (<c>sm.mergeShell</c>). Answers
    /// <c>sm:merge-shell:result { merged, busy, found }</c>. A daemon that predates it keeps the shell: an error, and nothing changes.
    /// </summary>
    private async Task RelayMergeShellAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ResolveSessionManagerId(ids);
        var scope = MethodScope("sm:merge-shell", ids, sessionManagerId);
        var rpcParams = SessionParams(sessionManagerId);
        if (await _nameEnding(payload).ConfigureAwait(false) is { Count: > 0 } named) rpcParams["processIds"] = named;
        if (payload.TryGetProperty("into", out var into) && into.ValueKind == JsonValueKind.String) rpcParams["into"] = into.GetString();

        var reply = await _pipeline.SendAsync(sessionManagerId, "sm.mergeShell", rpcParams, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            scope.Error(reply.Refusal!.Message ?? "sm.mergeShell failed");
            return;
        }
        if (!reply.TryGetResult(out var result))
        {
            scope.Error(BridgeRefusals.NoResult("sm.mergeShell"));
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId,
            ["merged"] = result.TryGetProperty("merged", out var merged) && merged.ValueKind == JsonValueKind.True,
            ["busy"] = result.TryGetProperty("busy", out var busy) && busy.ValueKind == JsonValueKind.True,
            ["found"] = !result.TryGetProperty("found", out var found) || found.ValueKind != JsonValueKind.False,
        });
    }

    /// <summary>
    /// "Clear" that holds across a reload without deleting anything. The frontend's clear folds the
    /// view, and <c>sm:get-history</c> rebuilds the view from the daemon's console timeline — so the
    /// daemon is told where the user cleared (<c>sm.markCleared</c>), and its history reply names the
    /// line (<c>clearedThroughSeq</c>). Answers <c>sm:mark-cleared:result { throughSeq }</c>. Every
    /// entry stays on the host: a clear is a view act, never the end of a session.
    /// </summary>
    private async Task RelayMarkClearedAsync(JsonElement payload, string route, string method, string? forward = null)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ResolveSessionManagerId(ids);
        var scope = MethodScope(route, ids, sessionManagerId);

        // The daemon marks a timeline only for a caller that names its shell (the stop rule's
        // `processIds`). The page says only WHICH process asks (`ending`); what that names is read
        // from the layout record by DesktopStopNames, and the daemon decides. Naming nothing is the
        // safe side: the daemon refuses a mark that does not name the shell.
        var rpcParams = SessionParams(sessionManagerId);
        if (await _nameEnding(payload).ConfigureAwait(false) is { Count: > 0 } named) rpcParams["processIds"] = named;
        if (forward is not null && payload.TryGetProperty(forward, out var forwarded)) rpcParams[forward] = forwarded.Clone();
        var reply = await _pipeline.SendAsync(sessionManagerId, method, rpcParams, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            scope.Error(reply.Refusal!.Message ?? $"{method} failed");
            return;
        }
        if (!reply.TryGetResult(out var result)
            || !result.TryGetProperty("throughSeq", out var throughEl)
            || throughEl.ValueKind != JsonValueKind.Number
            || !throughEl.TryGetInt64(out var throughSeq))
        {
            // Not a silent success: without throughSeq the caller cannot know the line was drawn.
            scope.Error(BridgeRefusals.NoResult(method));
            return;
        }

        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId,
            ["throughSeq"] = throughSeq,
        });
    }

    private async Task HandleSmListProcessesAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ResolveSessionManagerId(ids);
        var scope = SmScope(ids, sessionManagerId);

        var records = SessionReconciler.ReadRecords(payload);
        var listParams = SessionParams(sessionManagerId);
        // Restore also asks which recorded pipes chats ended with their transcript kept (an exit keeps
        // it; only the user's Close forgets) — the daemon answers from its own store.
        // And which recorded terminals left an OSC 7577 resume command there (the daemon decides
        // what it is; the page only offers it).
        if (records is { Count: > 0 })
        {
            var recordedIds = records.Select(r => r.Id).Distinct(StringComparer.Ordinal).Take(256).ToList();
            listParams["transcriptsFor"] = recordedIds;
            listParams["resumeFor"] = recordedIds;
        }
        var bridge = await _pipeline.AcquireAsync(sessionManagerId, scope);
        if (bridge is null) return;
        var reply = await _pipeline.CallAsync(bridge, "sm.listProcesses", listParams, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            scope.Error(reply.Refusal!.Message ?? "sm.listProcesses failed");
            return;
        }
        if (!reply.TryGetResult(out var result))
        {
            // Restore waits on this list; nothing at all is indistinguishable from a lost reply,
            // and the frontend must not read "could not verify" as "gone".
            scope.Error(BridgeRefusals.NoResult("sm.listProcesses"));
            return;
        }

        // A recorded terminal this manager does not list may still run on the host under another manager: one
        // the daemon never rebuilt (a live upgrade that handed terminals without their manager), or one it holds
        // that is not the owner's current one. Only asked of a host this backend knows the manager on, so the
        // answer is the recorded host's own.
        if (records is { Count: > 0 } && _pipeline.RouteFor(sessionManagerId).IsKnown)
            result = await WithOrphanedTerminalsAsync(bridge, result, records).ConfigureAwait(false);

        // Stamp the session manager onto the reply. sm.listProcesses returns only { processes },
        // so two managers listing concurrently produce replies the frontend cannot tell apart —
        // restore reattaches against a specific manager and must not act on another one's list.
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId,
            ["processes"] = result.TryGetProperty("processes", out var procsEl) ? procsEl.Clone() : null,
        };
        // Forwarded verbatim when the host sends it, ABSENT when it does not (an older daemon).
        // A recorded attachment missing from this list is only forgotten when the list proves it
        // came from the same daemon that recorded it; unknown on either side keeps the old
        // behaviour rather than inventing proof of a restart.
        if (BridgeRefusals.DaemonInstanceId(result) is { } daemonInstanceId)
            fields["daemonInstanceId"] = daemonInstanceId;

        // Restore's question — which of the processes it recorded survived, and what a missing one
        // MEANS — answered by the reconcile rule, per record (SessionReconciler.ForRecords). For a
        // list that does not name its daemon, the daemon this GUI last saw on the connection.
        if (result.TryGetProperty("keptTranscripts", out var keptEl) && keptEl.ValueKind == JsonValueKind.Array)
            fields["keptTranscripts"] = keptEl.Clone();
        if (result.TryGetProperty("resumable", out var resumableEl) && resumableEl.ValueKind == JsonValueKind.Object)
            fields["resumable"] = resumableEl.Clone();
        // What a stop or replace cut off and the daemon decided comes back by itself (its shutdown ledger), verbatim.
        if (result.TryGetProperty("continuable", out var continuableEl) && continuableEl.ValueKind == JsonValueKind.Object)
            fields["continuable"] = continuableEl.Clone();
        if (records is { Count: > 0 })
        {
            var config = sessionManagerId is not null && _registry.TryGet(sessionManagerId, out var known) ? known : null;
            var lastSeen = config is null ? null : _registry.Daemons.For(config.ConnectionKey);
            fields["verdicts"] = SessionReconciler.ToWire(SessionReconciler.FromProcessList(result, records, lastSeen, config));
        }

        // The request's ids, as sm:history does. Without them two concurrent lists of one manager
        // both took the first reply.
        scope.ResultAs("sm:processes", fields);
    }

    /// <summary>
    /// <paramref name="result"/> with the recorded terminals it does not list but the host runs live under
    /// another manager (<see cref="SessionManagerRetirement.FindLiveElsewhereAsync"/>) appended as running
    /// (<c>orphaned: true</c>), so restore reattaches them under the owner's current manager — on the
    /// same host, and the daemon types into and attaches a terminal by process id — instead of
    /// reporting live terminals as casualties of a restart.
    /// </summary>
    internal static async Task<JsonElement> WithOrphanedTerminalsAsync(BeagleTerm.Pty.Transport.ISessionBridge bridge,
        JsonElement result, IReadOnlyCollection<RecordedSession> records)
    {
        var listed = new HashSet<string>(StringComparer.Ordinal);
        if (result.TryGetProperty("processes", out var procs) && procs.ValueKind == JsonValueKind.Array)
            foreach (var p in procs.EnumerateArray())
                if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("id", out var idEl)
                    && idEl.ValueKind == JsonValueKind.String && idEl.GetString() is { } id)
                    listed.Add(id);
        var missing = records.Select(r => r.Id).Where(id => !listed.Contains(id)).Distinct(StringComparer.Ordinal).ToList();
        if (missing.Count == 0) return result;
        var orphaned = await SessionManagerRetirement.FindLiveElsewhereAsync(bridge, missing).ConfigureAwait(false);
        if (orphaned.Count == 0) return result;

        var node = System.Text.Json.Nodes.JsonNode.Parse(result.GetRawText())!.AsObject();
        if (node["processes"] is not System.Text.Json.Nodes.JsonArray array)
            node["processes"] = array = new System.Text.Json.Nodes.JsonArray();
        foreach (var id in orphaned)
            array.Add(new System.Text.Json.Nodes.JsonObject { ["id"] = id, ["state"] = "running", ["orphaned"] = true });
        return JsonDocument.Parse(node.ToJsonString()).RootElement.Clone();
    }

    private async Task HandleSmCompletionsAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ResolveSessionManagerId(ids);
        var scope = MethodScope("sm:completions", ids, sessionManagerId);

        var input = payload.TryGetProperty("input", out var inEl) ? inEl.GetString() : null;
        var cursorPosition = payload.TryGetProperty("cursorPosition", out var cpEl)
            && cpEl.ValueKind == JsonValueKind.Number ? cpEl.GetInt32() : 0;
        var requestId = payload.TryGetProperty("requestId", out var ridEl) ? ridEl.GetString() : null;

        var rpcParams = SessionParams(sessionManagerId, "sessionManagerId");
        rpcParams["input"] = input;
        rpcParams["cursorPosition"] = cursorPosition;
        // The bar's mode: a bash-mode path is completed the bash way by the daemon (BashModeCompletion).
        if (payload.TryGetProperty("bashMode", out var bashEl) && bashEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            rpcParams["bashMode"] = bashEl.GetBoolean();
        if (requestId is not null) rpcParams["requestId"] = requestId;

        // Cancellable: a completion is superseded at keystroke rate, and an abandoned one would
        // otherwise hold the session's runspace and dispatch chain ahead of the next command.
        var reply = await _pipeline.SendAsync(sessionManagerId, "sm.getCompletions", rpcParams, scope,
            GuiRequestCancellation.Token);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            scope.Error(reply.Refusal!.Message ?? "sm.getCompletions failed");
            return;
        }
        if (!reply.TryGetResult(out var result))
        {
            scope.Error(BridgeRefusals.NoResult("sm.getCompletions"));
            return;
        }

        var merged = MessageSenderReplyExtensions.Flatten(result);
        if (requestId is not null) merged["requestId"] = requestId;
        scope.ResultAs("completions:result", merged);
    }

    /// <summary>
    /// The command bar's help popup: the schema and help of the command under the caret, read by
    /// the host that owns the session (sm.commandHelp). Cancellable like completions — it is asked
    /// for at typing rate and a superseded one must not hold the runspace.
    /// </summary>
    private async Task HandleSmCommandHelpAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ResolveSessionManagerId(ids);
        var scope = MethodScope("sm:command-help", ids, sessionManagerId);

        var input = payload.TryGetProperty("input", out var inEl) && inEl.ValueKind == JsonValueKind.String
            ? inEl.GetString() : null;
        var cursorPosition = payload.TryGetProperty("cursorPosition", out var cpEl)
            && cpEl.ValueKind == JsonValueKind.Number ? cpEl.GetInt32() : input?.Length ?? 0;

        var rpcParams = SessionParams(sessionManagerId, "sessionManagerId");
        rpcParams["input"] = input ?? "";
        rpcParams["cursorPosition"] = cursorPosition;

        var reply = await _pipeline.SendAsync(sessionManagerId, "sm.commandHelp", rpcParams, scope,
            GuiRequestCancellation.Token);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            scope.Error(reply.Refusal!.Message ?? "sm.commandHelp failed");
            return;
        }
        if (!reply.TryGetResult(out var result))
        {
            scope.Error(BridgeRefusals.NoResult("sm.commandHelp"));
            return;
        }

        scope.Result(MessageSenderReplyExtensions.Flatten(result));
    }

    /// <summary>
    /// The two-way grid requests (<c>sm:grid-select</c>, <c>sm:grid-editable</c>, <c>sm:grid-edit-plan</c>): one RPC
    /// each to the daemon that owns the session (<c>sm.grid.*</c>, SmRuntimeRpcHandler.Grid), which decides
    /// everything — what <c>$sel</c> holds, which cells can be edited and with which command. This hop carries the
    /// named fields as they came and answers <c>{method}:result</c> / <c>:error</c> with the request's ids.
    /// </summary>
    private Task RelayGridAsync(JsonElement payload, string method, string rpcMethod, params string[] fields) =>
        RelayAsync(payload, method, rpcMethod, fields, null);

    /// <param name="added">A parameter this process adds to the page's own fields.</param>
    private async Task RelayAsync(JsonElement payload, string method, string rpcMethod, string[] fields, (string Name, object? Value)? added)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ResolveSessionManagerId(ids);
        var scope = MethodScope(method, ids, sessionManagerId);

        var rpcParams = SessionParams(sessionManagerId, "sessionManagerId");
        foreach (var field in fields)
            if (payload.TryGetProperty(field, out var value)) rpcParams[field] = value.Clone();
        if (added is { } extra) rpcParams[extra.Name] = extra.Value;

        var reply = await _pipeline.SendAsync(sessionManagerId, rpcMethod, rpcParams, scope, GuiRequestCancellation.Token);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            scope.Error(reply.Refusal!.Message ?? $"{rpcMethod} failed");
            return;
        }
        if (!reply.TryGetResult(out var result))
        {
            scope.Error(BridgeRefusals.NoResult(rpcMethod));
            return;
        }
        scope.Result(MessageSenderReplyExtensions.Flatten(result));
    }

    private async Task HandleSmChildrenAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ResolveSessionManagerId(ids);
        var scope = MethodScope("sm:children", ids, sessionManagerId);

        var path = payload.TryGetProperty("path", out var pathEl) ? pathEl.GetString() : null;
        var requestId = payload.TryGetProperty("requestId", out var ridEl) ? ridEl.GetString() : null;

        var rpcParams = SessionParams(sessionManagerId, "sessionManagerId");
        rpcParams["path"] = path;
        if (requestId is not null) rpcParams["requestId"] = requestId;
        // A file tree's expansion asks for trimmed rows (ListingRows); anything else is passed as absent.
        if (payload.TryGetProperty("rows", out var rowsEl) && rowsEl.ValueKind == JsonValueKind.String) rpcParams["rows"] = rowsEl.GetString();

        var reply = await _pipeline.SendAsync(sessionManagerId, "sm.getChildren", rpcParams, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            scope.Error(reply.Refusal!.Message ?? "sm.getChildren failed");
            return;
        }
        if (!reply.TryGetResult(out var result))
        {
            scope.Error(BridgeRefusals.NoResult("sm.getChildren"));
            return;
        }

        var merged = MessageSenderReplyExtensions.Flatten(result);
        if (requestId is not null) merged["requestId"] = requestId;
        if (path is not null) merged["path"] = path;
        scope.ResultAs("children:result", merged);
    }

    private Task HandleSmListActiveAsync(JsonElement payload)
    {
        var sessions = _registry.GetAll()
            .Select(entry =>
            {
                var (kind, uri) = SessionTransportRegistry.GetKindAndUri(entry.Config);
                return new
                {
                    sessionManagerId = entry.SessionManagerId,
                    connectionKind = kind,
                    connectionUri = uri,
                    connectionKey = entry.Config.ConnectionKey,
                    hostLabel = entry.Config.HostLabel,
                    computerName = _registry.ComputerNames.For(entry.Config.ConnectionKey)
                        ?? entry.Config.ComputerNameFor(null),
                };
            })
            .ToArray();

        _sender.ReplyAs("sm:active-list", RequestIds.From(payload),
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["sessionManagers"] = sessions });
        return Task.CompletedTask;
    }
}
