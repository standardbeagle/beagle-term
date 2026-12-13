using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Acp;
using BeagleTerm.Agents;
using BeagleTerm.Terminal;
using GitHub.Copilot.SDK;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Handles the <c>copilot.*</c> RPC surface: <c>create</c>, <c>send</c>, <c>abort</c>,
/// <c>kill</c>, <c>listModels</c>, <c>authStatus</c>, and the attach trio <c>list</c> /
/// <c>attach</c> / <c>detach</c>.
///
/// <para>
/// Wraps the GitHub Copilot SDK (CopilotClient + CopilotSession) and forwards SDK events as
/// JSON-RPC notifications to the session's OWNER. Not broadcast: an earlier
/// <c>BroadcastNotification</c> sent one GUI's Copilot stream to every connected client, and
/// this docstring went on claiming that was the design long after it was fixed.
/// </para>
/// <para>
/// A disconnect releases ownership without disposing the session; what it produces meanwhile
/// buffers in <see cref="AgentSessionJournal"/> and replays on <c>copilot.attach</c>.
/// </para>
/// </summary>
internal sealed class CopilotRpcHandler : RpcHandlerBase, IAsyncDisposable
{
    private CopilotClient? _client;
    private readonly SemaphoreSlim _clientLock = new(1, 1);
    private readonly ConcurrentDictionary<string, SessionWrapper> _sessions = new();
    /// <summary>
    /// Ownership, transcript and detach state. Copilot events must reach only the owning client
    /// (per-connection isolation); an earlier BroadcastNotification leaked one GUI's Copilot
    /// stream to every connected client. Ownership is separate from LIFETIME: a disconnect
    /// releases the session instead of disposing it. See <see cref="AgentSessionJournal"/>.
    /// </summary>
    private readonly AgentSessionJournal _journal;

    /// <summary>
    /// The ordered send chain, the created-gate and the attach sequence, shared with ACP (see
    /// <see cref="AgentSurface"/>). Copilot used to fire its writes and forget them — out of order
    /// under contention for the client's write lock — and had no gate at all.
    /// </summary>
    private readonly AgentSurface _surface;
    private int _disposed;

    public CopilotRpcHandler(ConcurrentDictionary<string, ServerClient> clients, TranscriptStore? transcripts = null)
    {
        _journal = new AgentSessionJournal("copilot", transcripts);
        _surface = new AgentSurface("copilot", _journal, clients);
        // See AcpRpcHandler: a store that cannot be read costs the recovered chats, not the daemon.
        try { _journal.RecoverFromStore(); }
        catch (Exception ex) { RpcErrorScrub.LogFault("copilot transcript recovery", ex); }

        Register("copilot.create", RpcWork.NewWork, HandleCreate);
        Register("copilot.send", RpcWork.Plumbing, HandleSend);
        Register("copilot.abort", RpcWork.Plumbing, HandleAbort);
        Register("copilot.kill", RpcWork.Plumbing, HandleKill);
        Register("copilot.listModels", RpcWork.Plumbing, HandleListModels);
        Register("copilot.authStatus", RpcWork.Plumbing, HandleAuthStatus);
        Register("copilot.list", RpcWork.Plumbing, HandleList);
        Register("copilot.attach", RpcWork.Plumbing, HandleAttach);
        Register("copilot.detach", RpcWork.Plumbing, (c, r, ct) => AgentSessionAttach.DetachAsync(_journal, c, r, ct));
        Register("copilot.permissionResponse", RpcWork.Plumbing, HandlePermissionResponse);
    }

    /// <summary>
    /// Test seam: registers a session wrapper with no live SDK session so a subsequent
    /// <c>copilot.send</c> deterministically faults through the handler's catch (used by the
    /// error-disclosure sentinel tests) without starting a real Copilot client/subprocess.
    /// </summary>
    internal void SeedNullSessionForTest(string sessionId) =>
        _sessions[sessionId] = new SessionWrapper(sessionId);

    /// <summary>
    /// Test seam: registers a DETACHED journal entry holding one buffered notification — the
    /// state <c>copilot.attach</c> reclaims after the owning GUI disconnected mid-turn — without
    /// starting a real Copilot client/subprocess.
    /// </summary>
    internal void SeedDetachedJournalSessionForTest(
        string sessionId, string model, string bufferedNotification)
    {
        var entry = _journal.Register(sessionId, "departed-client", model, cwd: null);
        entry.DetachIf("departed-client");
        entry.Record(bufferedNotification);
    }

    /// <summary>
    /// Test seam: a session HELD by <paramref name="ownerClientId"/>, with a live-handle wrapper
    /// but no SDK session — enough for the ownership checks on send/abort/kill to be exercised.
    /// </summary>
    internal void SeedOwnedNullSessionForTest(string sessionId, string ownerClientId, bool ephemeral = false)
    {
        _journal.Register(sessionId, ownerClientId, "gpt-4.1", cwd: null);
        _sessions[sessionId] = new SessionWrapper(sessionId) { Ephemeral = ephemeral };
    }

    /// <summary>
    /// Test seam: a session held by <paramref name="ownerClientId"/> with no SDK session, and the
    /// two SDK configs <c>copilot.create</c> would hand the SDK for it — a fresh create and a
    /// resume — built by the same code, so a test can drive the REAL permission and user-input
    /// callbacks the SDK would call.
    /// </summary>
    internal (SessionConfig Create, ResumeSessionConfig Resume) SeedOwnedSessionConfigsForTest(
        string sessionId, string ownerClientId, string? permissionMode = null, bool ephemeral = false)
    {
        _journal.Register(sessionId, ownerClientId, "gpt-4.1", cwd: null);
        var wrapper = new SessionWrapper(sessionId)
        {
            Ephemeral = ephemeral,
            PermissionMode = AgentPermissionPrompts.ParseMode(permissionMode),
        };
        _sessions[sessionId] = wrapper;
        // Announced, as a created session is: the SDK only asks once copilot.created has gone out.
        _surface.MarkCreated(sessionId);
        var onPermission = PermissionHandlerFor(sessionId, wrapper);
        var onUserInput = UserInputHandlerFor(sessionId, wrapper);
        return (BuildCreateConfig(sessionId, model: null, systemPrompt: null, onPermission, onUserInput),
            BuildResumeConfig(model: null, onPermission, onUserInput));
    }

    /// <summary>Test seam: an attach's claim whose replay was never drained (its handler failed).</summary>
    internal void OpenAbandonedReplayForTest(string sessionId, string clientId) => _journal.Attach(sessionId, clientId);

    /// <summary>Test seam: routes one notification the way a live SDK event does.</summary>
    internal void SendToOwnerForTest(string sessionId, string method, object payload)
        => _surface.Send(sessionId, method, payload);

    /// <summary>Test seam: whether a live handle and a journal entry exist for the session.</summary>
    internal (bool Live, bool Journaled, string? Owner) SessionStateForTest(string sessionId)
        => (_sessions.ContainsKey(sessionId), _journal.TryGet(sessionId, out _), _journal.OwnerOf(sessionId));

    /// <summary>
    /// Test seam: runs after the create has reserved its journal slot and before the Copilot
    /// client is started, so a create can be failed deterministically (the missing/unauthenticated
    /// CLI case) without a real CLI on the box.
    /// </summary>
    internal Func<Task>? CreateReservedForTest { get; set; }

    private async Task HandleCreate(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var sessionId = request.GetStringParam("sessionId");
        if (string.IsNullOrEmpty(sessionId))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionId' parameter", cancellationToken);
            return;
        }

        var correlationId = request.GetStringParam("correlationId");
        var model = request.GetStringParam("model");
        var systemPrompt = request.GetStringParam("systemPrompt");
        var initialPrompt = request.GetStringParam("initialPrompt");
        // A resume of a conversation a replace cut off mid-turn: the continuation is its first prompt (ShutdownLedger).
        var continued = string.IsNullOrWhiteSpace(initialPrompt)
            ? Shutdown.ChatContinuation.Take(Ledger, Shutdown.LedgerKinds.Copilot, request.GetStringParam("resumeSessionId"))
            : null;
        if (continued is not null) initialPrompt = continued;
        // A one-shot (/ai): nothing records or restores it, so a client disconnect ends it rather
        // than detaching it (see CleanupClient). A chat panel's session never sets this.
        var ephemeral = request.GetParam("ephemeral") is { ValueKind: JsonValueKind.True };
        // Tool permissions are ASKED unless the client explicitly opted this session out
        // (permissionMode: "approveAll"). Absent or unrecognised is "ask" — never the reverse.
        var permissionMode = AgentPermissionPrompts.ParseMode(request.GetStringParam("permissionMode"));

        // Reserve, then commit on success — the ACP shape (AgentSessionJournal.ReserveCreate). A
        // live journal entry is a collision even when the SDK map does not hold the id (a
        // detached session is journal-only), and is refused before the client is started so the
        // refusal is immediate and cannot roll back — or overwrite — the other session's entry.
        // An EXITED or recovered entry may be replaced, but only by a create that SUCCEEDS: this
        // used to Forget it (deleting its transcript) up front, so a restart attempted with the
        // CLI missing or signed out lost the very conversation it was trying to continue.
        var registration = _journal.ReserveCreate(sessionId, client.Id, model ?? "gpt-4.1", cwd: null,
            out var previous, allowExited: true);
        if (registration is null)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"Session ID collision: {sessionId}", cancellationToken);
            return;
        }
        // Gated afresh: what the SDK says before copilot.created goes out is held for it.
        _surface.BeginCreate(sessionId, correlationId);

        CopilotSession? session = null;
        // Rollback below undoes only what THIS create did. Both maps are keyed by a
        // client-chosen id, so a create that reuses a live session's id and then fails late
        // (client start, CreateSessionAsync) must not tear down the OTHER session's entries:
        // its SDK handle would keep running while copilot.list no longer showed it, attach said
        // missing, and its notifications went nowhere.
        var addedToSessions = false;
        var committed = false;
        try
        {
            if (CreateReservedForTest is { } reserved) await reserved();
            await EnsureClientStartedAsync();

            var wrapper = new SessionWrapper(sessionId) { Ephemeral = ephemeral, PermissionMode = permissionMode };
            if (permissionMode == AgentPermissionMode.ApproveAll)
                ServerLog.Log($"Copilot session {sessionId}: permissionMode=approveAll — tool calls will run without asking");

            // One pair of callbacks for create AND resume: a resumed conversation asks exactly
            // as a fresh one does.
            var onPermission = PermissionHandlerFor(sessionId, wrapper);
            var onUserInput = UserInputHandlerFor(sessionId, wrapper);

            // A restart of a recovered chat resumes the SDK's own persisted session — the CLI
            // keeps its state on disk, which is what survives the daemon. Sessions are created
            // under the GUI's id (SessionId below) precisely so the recovered id IS the SDK's.
            // A resume the SDK refuses (aged out, different install) falls through to a fresh
            // session rather than failing the chat: the replayed transcript is the fallback.
            var resumeSessionId = request.GetStringParam("resumeSessionId");
            if (!string.IsNullOrEmpty(resumeSessionId))
            {
                try
                {
                    session = await _client!.ResumeSessionAsync(resumeSessionId,
                        BuildResumeConfig(model, onPermission, onUserInput)).ConfigureAwait(false);
                    ServerLog.Log($"Copilot session resumed: sdk={resumeSessionId} as id={sessionId}");
                }
                catch (Exception ex)
                {
                    ServerLog.Log($"Copilot resume of {resumeSessionId} failed ({ex.GetType().Name}: {ex.Message}); starting a new session");
                    session = null;
                }
            }

            session ??= await _client!.CreateSessionAsync(
                BuildCreateConfig(sessionId, model, systemPrompt, onPermission, onUserInput)).ConfigureAwait(false);

            wrapper.Session = session;

            if (!_sessions.TryAdd(sessionId, wrapper))
            {
                var duplicate = session;
                session = null; // handed off; the catch below must not dispose it twice
                await duplicate.DisposeAsync().ConfigureAwait(false);
                _journal.RollbackCreate(registration, previous);
                _surface.ForgetPending(sessionId);
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"Session ID collision: {sessionId}", cancellationToken);
                return;
            }
            addedToSessions = true;

            WireSessionEvents(session, sessionId, wrapper);
            // The success point: the reservation becomes the session, its (so far memory-only)
            // transcript starts persisting, and whatever entry it replaced is gone for good.
            // The SDK's own id for the conversation. Equal to ours on a fresh create; after a
            // resume it is the ORIGINAL session's, while this entry lives under the new id the GUI
            // minted — so a second restart that resumed by the journal key asked the SDK for a
            // session it never had and silently started over under a button labelled Resume.
            _journal.CommitCreate(registration, agentSessionId: session.SessionId);
            committed = true;
        }
        catch (Exception ex)
        {
            // Undo everything create did, not just the live-handle map: a journal entry with no
            // session behind it would list, attach and replay as if the chat existed, and an
            // undisposed SDK session is a leaked CLI-side conversation. Guarded on "we put it
            // there": an unconditional Forget on an id collision forgot the live session.
            if (addedToSessions) _sessions.TryRemove(sessionId, out _);
            if (session is not null)
            {
                try { await session.DisposeAsync().ConfigureAwait(false); }
                catch { /* best-effort */ }
            }
            // Uncommitted: put back the entry this create displaced (exited or recovered, with
            // its transcript untouched on disk), or drop the reservation if there was none.
            if (!committed)
            {
                _journal.RollbackCreate(registration, previous);
                _surface.ForgetPending(sessionId);
            }
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "copilot.create", ex,
                cancellationToken);
            return;
        }

        // Commit, not response delivery, is the lifetime boundary (as in acp.create): a client
        // that vanished before its reply is a detached owner, not a failed create.
        try
        {
            await client.WriteResponseAsync(request.Id, new { sessionId, correlationId },
                cancellationToken);
        }
        catch (Exception ex)
        {
            _journal.Detach(sessionId, client.Id);
            RpcErrorScrub.LogFault("copilot.create response", ex);
        }
        if (client.IsFaulted) _journal.Detach(sessionId, client.Id);
        if (ephemeral && !client.IsLiveHolder)
        {
            // Committed after its client's cleanup walked the journal: nobody will ever read or
            // close this one-shot, so end it now as that cleanup would have.
            _journal.Detach(sessionId, client.Id);
            await EndEphemeralSessionsAsync([sessionId]);
            return;
        }

        _surface.Send(sessionId, "copilot.created", new { sessionId, correlationId, continued });
        // Release whatever the SDK said before the created went out, now that the GUI can bind it.
        _surface.MarkCreated(sessionId);

        // A one-shot ends after its turn (the idle event) — but an agent that never finishes its
        // turn, after the page that asked was reloaded, would have nothing left to end it. Bound
        // its life; a session already ended by then is not touched (the wrapper must still match).
        if (ephemeral && _sessions.TryGetValue(sessionId, out var oneShot))
        {
            var lifetime = OneShotMaxLifetime;
            _ = Task.Run(async () =>
            {
                await Task.Delay(lifetime).ConfigureAwait(false);
                if (_sessions.TryGetValue(sessionId, out var still) && ReferenceEquals(still, oneShot))
                    ServerLog.Log($"Copilot: one-shot {sessionId} outlived {lifetime.TotalMinutes:0.#} min; ending it");
                await EndFinishedOneShotAsync(sessionId, oneShot).ConfigureAwait(false);
            });
        }

        // The session exists and the client has been answered, so a failing initial prompt is a
        // turn error on a live chat, not a failed create — it must not tear the session down or
        // write a second reply to a request that already has one.
        if (!string.IsNullOrWhiteSpace(initialPrompt))
        {
            if (_sessions.TryGetValue(sessionId, out var created))
            {
                created.TurnInFlight = true;
                BeginTurn(sessionId, created);
            }
            try
            {
                await session!.SendAsync(new MessageOptions { Prompt = initialPrompt })
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (created is not null) created.TurnInFlight = false;
                RpcErrorScrub.LogFault("copilot.create initialPrompt", ex);
                // B11: the turn the send began ends failed, and the error that says so carries
                // the state that End produced. No turn state (no wrapper): the error as before.
                if (created is not null)
                    created.Turns.End(AgentTurnOutcomes.Failed, a => SendToOwner(sessionId, "copilot.error", new
                    {
                        sessionId,
                        error = "Initial prompt could not be sent",
                        turnState = a.State.ToWire(),
                    }), announceUnchanged: true);
                else
                    SendToOwner(sessionId, "copilot.error", new
                    {
                        sessionId,
                        error = "Initial prompt could not be sent"
                    });
            }
        }
    }

    /// <summary>
    /// The SDK reported the session gone (<c>session.shutdown</c>). The live handle is dropped
    /// and the journal entry marked exited — not forgotten — so a client that was disconnected at
    /// that moment still learns of the exit on reattach, and the retention sweep can prune it
    /// later. Until this existed nothing ever called <see cref="AgentSessionJournal.MarkExited"/>
    /// for Copilot, so <see cref="PruneExitedSessions"/> pruned nothing and dead chats lived as
    /// long as the daemon.
    ///
    /// <para>
    /// The shutdown belongs to the wrapper whose session raised it, and only that wrapper is
    /// removed. By id alone, the shutdown a session's own dispose raises during
    /// <c>copilot.kill</c> (which already announced the exit) sent a second <c>copilot.exited</c>,
    /// and a killed predecessor's late shutdown under an id a restart reused tore down the live
    /// session that now held it. A wrapper no longer in the map has been ended by whoever removed
    /// it, and that path announced its own exit.
    /// </para>
    /// </summary>
    private void OnSessionShutdown(string sessionId, SessionWrapper wrapper)
    {
        if (!_sessions.TryRemove(new KeyValuePair<string, SessionWrapper>(sessionId, wrapper))) return;

        // A prompt the SDK is still awaiting would otherwise wait forever.
        Interlocked.Exchange(ref wrapper.PendingInputRequest, null)?.TrySetCanceled();
        // And a tool it asked to run is refused: nobody can answer for a session that is gone.
        wrapper.Permissions.ReleaseAll();

        if (wrapper.Session is { } session)
        {
            // Off the event thread: this runs inside the session's own dispatcher.
            _ = Task.Run(async () =>
            {
                try { await session.DisposeAsync().ConfigureAwait(false); }
                catch { /* best-effort */ }
            });
        }

        // Marked first: the exit passes the created-gate either way, and the journal records it
        // for a detached owner.
        _journal.MarkExited(sessionId);
        SendToOwner(sessionId, "copilot.exited", new { sessionId });
        ServerLog.Log($"Copilot session exited: id={sessionId}");
    }

    /// <summary>
    /// Test seam: drives the same path a <c>session.shutdown</c> SDK event does, for the id's live
    /// wrapper — seeding a handle-less one when a test seeded the journal alone.
    /// </summary>
    internal void SimulateSessionShutdownForTest(string sessionId)
        => OnSessionShutdown(sessionId, _sessions.GetOrAdd(sessionId, id => new SessionWrapper(id)));

    /// <summary>Test seam: a shutdown raised by an SDK session that is no longer the id's live one.</summary>
    internal void SimulateStaleSessionShutdownForTest(string sessionId)
        => OnSessionShutdown(sessionId, new SessionWrapper(sessionId));

    private SessionConfig BuildCreateConfig(string sessionId, string? model, string? systemPrompt,
        PermissionRequestHandler onPermission, UserInputHandler onUserInput) => new()
    {
        SessionId = sessionId,
        Model = model ?? "gpt-4.1",
        Streaming = true,
        SystemMessage = new SystemMessageConfig
        {
            Content = BuildSystemMessage(systemPrompt),
            Mode = SystemMessageMode.Append
        },
        InfiniteSessions = new InfiniteSessionConfig { Enabled = true },
        OnPermissionRequest = onPermission,
        OnUserInputRequest = onUserInput,
    };

    private static ResumeSessionConfig BuildResumeConfig(string? model,
        PermissionRequestHandler onPermission, UserInputHandler onUserInput) => new()
    {
        Model = model,
        Streaming = true,
        InfiniteSessions = new InfiniteSessionConfig { Enabled = true },
        OnPermissionRequest = onPermission,
        OnUserInputRequest = onUserInput,
    };

    /// <summary>
    /// The SDK's tool permission callback for one session. It ASKS: the request is journaled and
    /// delivered to the owner as <c>copilot.permissionRequest</c>, and the callback waits for a
    /// <c>copilot.permissionResponse</c> naming that request id. Nothing else answers it — a
    /// client disconnect leaves it waiting (ownership is not lifetime), a reattach re-presents it
    /// (<c>copilot.attached.pendingPermissions</c>), and a replayed transcript is only history:
    /// the request notification carries no decision. Ending the session releases it as a denial.
    ///
    /// <para>
    /// This used to return <c>Approved</c> for every request, so every shell command, file write
    /// and URL fetch the model chose ran without the user ever seeing it. Unrestricted approval
    /// now exists only as the explicit create-time <c>permissionMode: "approveAll"</c>.
    /// </para>
    /// </summary>
    private PermissionRequestHandler PermissionHandlerFor(string sessionId, SessionWrapper wrapper) =>
        async (request, invocation) =>
        {
            if (wrapper.PermissionMode == AgentPermissionMode.ApproveAll)
            {
                ServerLog.Log($"Copilot session {sessionId}: '{request.Kind}' approved without asking (permissionMode=approveAll)");
                return new PermissionRequestResult { Kind = PermissionRequestResultKind.Approved };
            }
            // A one-shot (/ai) has no surface that can answer, and nothing reattaches to it: a
            // request it raised would wait out its lifetime cap. Refused at once instead.
            if (wrapper.Ephemeral)
            {
                ServerLog.Log($"Copilot one-shot {sessionId}: '{request.Kind}' denied (a one-shot cannot ask)");
                return new PermissionRequestResult { Kind = PermissionRequestResultKind.DeniedCouldNotRequestFromUser };
            }

            var (prompt, decisionTask) = wrapper.Permissions.Open(request.Kind, request.ToolCallId, request.ExtensionData);
            SendToOwner(sessionId, "copilot.permissionRequest", AgentPermissionPrompts.ToPayload(sessionId, prompt));
            var decision = await decisionTask.ConfigureAwait(false);
            SendToOwner(sessionId, "copilot.permissionResolved", new
            {
                sessionId,
                requestId = prompt.RequestId,
                decision = AgentPermissionPrompts.WireName(decision),
            });
            ServerLog.Log($"Copilot session {sessionId}: '{prompt.Kind}' {AgentPermissionPrompts.WireName(decision)}");

            if (decision == AgentPermissionDecision.Cancel && wrapper.Session is { } session)
            {
                // Cancel stops the turn too. Off this callback: the SDK is waiting on its result.
                _ = Task.Run(async () =>
                {
                    try { await session.AbortAsync().ConfigureAwait(false); }
                    catch (Exception ex) { RpcErrorScrub.LogFault("copilot permission cancel abort", ex); }
                });
            }
            return new PermissionRequestResult { Kind = ToSdkResult(decision) };
        };

    private static PermissionRequestResultKind ToSdkResult(AgentPermissionDecision decision) => decision switch
    {
        AgentPermissionDecision.Approve => PermissionRequestResultKind.Approved,
        AgentPermissionDecision.Deny or AgentPermissionDecision.Cancel => PermissionRequestResultKind.DeniedInteractivelyByUser,
        _ => PermissionRequestResultKind.DeniedCouldNotRequestFromUser,
    };

    /// <summary>
    /// Conversational input (<c>ask_user</c>): a question answered with text via <c>copilot.send</c>.
    /// Deliberately separate from tool permissions — an answer typed here never approves a tool.
    /// </summary>
    private UserInputHandler UserInputHandlerFor(string sessionId, SessionWrapper wrapper) =>
        async (request, invocation) =>
        {
            SendToOwner(sessionId, "copilot.inputRequest", new
            {
                sessionId,
                question = request.Question ?? ""
            });
            var tcs = new TaskCompletionSource<UserInputResponse>();
            Volatile.Write(ref wrapper.PendingInputRequest, tcs);
            return await tcs.Task.ConfigureAwait(false);
        };

    /// <summary>
    /// The user's answer to one <c>copilot.permissionRequest</c>: <c>{sessionId, requestId,
    /// decision: "approve" | "deny" | "cancel"}</c>. Owner-checked — approving a tool call in a
    /// conversation another window holds is that window's decision — and an answer that decided
    /// nothing (stale id, already answered, session gone) is an error, never an "ok".
    /// </summary>
    private async Task HandlePermissionResponse(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var sessionId = request.GetStringParam("sessionId");
        var requestId = request.GetStringParam("requestId");
        if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(requestId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionId' and/or 'requestId' parameter", cancellationToken);
            return;
        }
        if (!AgentPermissionPrompts.TryParseDecision(request.GetStringParam("decision"), out var decision))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Unknown permission decision; expected 'approve', 'deny' or 'cancel'", cancellationToken);
            return;
        }

        if (await OwnershipGuard.RefuseIfForeignAsync(client, request, _journal.OwnerOf(sessionId), cancellationToken))
            return;

        var answered = _sessions.TryGetValue(sessionId, out var wrapper)
            && wrapper.Permissions.Respond(requestId, decision);
        if (request.IsNotification) return;

        if (answered)
            await client.WriteResponseAsync(request.Id, new { ok = true, sessionId, requestId }, cancellationToken);
        else
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "That permission request is no longer waiting for an answer — it was already answered, released, or belongs to an agent that has exited",
                cancellationToken);
    }

    private async Task HandleSend(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var sessionId = request.GetStringParam("sessionId");
        var content = request.GetStringParam("content");

        if (string.IsNullOrEmpty(sessionId) || content is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionId' and/or 'content' parameter", cancellationToken);
            return;
        }

        // Injecting a prompt (or answering an input request) in a chat another window holds is a
        // mutation of that window's conversation — the check acp.input makes (OwnershipGuard).
        if (await OwnershipGuard.RefuseIfForeignAsync(client, request, _journal.OwnerOf(sessionId), cancellationToken))
            return;

        if (!_sessions.TryGetValue(sessionId, out var wrapper))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                _journal.DescribeMissing(sessionId), cancellationToken);
            return;
        }

        try
        {
            var tcs = Interlocked.Exchange(ref wrapper.PendingInputRequest, null);
            if (tcs != null)
            {
                tcs.SetResult(new UserInputResponse { Answer = content, WasFreeform = true });
            }
            else
            {
                var session = wrapper.Session
                    ?? throw new InvalidOperationException($"Session {sessionId} not initialized");
                wrapper.TurnInFlight = true;
                // B11: a prompt begins a turn when none is open (a send during a turn begins
                // nothing). An answer to an input request, above, never does.
                BeginTurn(sessionId, wrapper);
                try
                {
                    await session.SendAsync(new MessageOptions { Prompt = content })
                        .ConfigureAwait(false);
                }
                catch
                {
                    wrapper.TurnInFlight = false;
                    // The turn it began ends failed. Announced as an idle with the state: the
                    // request's own error reply goes to the requester, the state to the holder.
                    EndTurn(sessionId, wrapper, AgentTurnOutcomes.Failed);
                    throw;
                }
            }

            await client.ReplyAsync(request, new { ok = true }, cancellationToken);
        }
        catch (Exception ex)
        {
            if (!request.IsNotification)
                await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "copilot.send", ex,
                    cancellationToken);
            else
                RpcErrorScrub.LogFault("copilot.send", ex);
        }
    }

    private async Task HandleAbort(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var sessionId = request.GetStringParam("sessionId");
        if (string.IsNullOrEmpty(sessionId))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionId' parameter", cancellationToken);
            return;
        }

        // Aborting someone else's turn is destructive in the same way killing it is.
        if (await OwnershipGuard.RefuseIfForeignAsync(client, request, _journal.OwnerOf(sessionId), cancellationToken))
            return;

        if (!_sessions.TryGetValue(sessionId, out var wrapper) || wrapper.Session is null)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                _journal.DescribeMissing(sessionId), cancellationToken);
            return;
        }

        try
        {
            // Stopping the turn refuses whatever tool it was waiting to run — the ACP rule. Not
            // final: the session lives on and may ask again on its next turn.
            wrapper.Permissions.ReleaseAll(final: false);
            await wrapper.Session.AbortAsync().ConfigureAwait(false);
            await client.WriteResponseAsync(request.Id, new { ok = true }, cancellationToken);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "copilot.abort", ex,
                cancellationToken);
        }
    }

    private async Task HandleKill(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var sessionId = request.GetStringParam("sessionId");
        if (string.IsNullOrEmpty(sessionId))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionId' parameter", cancellationToken);
            return;
        }

        // Destructive, so owner-checked like acp.close. A DETACHED session has no holder and
        // stays killable by anyone — the reattach contract, not a hole (see OwnershipGuard).
        if (await OwnershipGuard.RefuseIfForeignAsync(client, request, _journal.OwnerOf(sessionId), cancellationToken))
            return;

        bool found;
        try
        {
            found = await KillIfHeldAsync(sessionId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "copilot.kill", ex,
                cancellationToken);
            return;
        }
        if (found)
        {
            await client.WriteResponseAsync(request.Id, new { ok = true }, cancellationToken);
            return;
        }
        await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
            _journal.DescribeMissing(sessionId), cancellationToken);
    }

    /// <summary>Whether this host holds the chat: a live handle or a journal entry.</summary>
    internal bool Holds(string sessionId) => _sessions.ContainsKey(sessionId) || _journal.TryGet(sessionId, out _);

    /// <summary>
    /// <c>copilot.kill</c>'s teardown, shared with <c>desktop.shutdown</c> (<see cref="DesktopWorkStop"/>):
    /// false when this host holds no such chat (no live handle and no journal entry), true once it
    /// is ended and forgotten. Throws on a failed teardown; the chat can be killed again.
    /// </summary>
    internal async Task<bool> KillIfHeldAsync(string sessionId, CancellationToken ct)
    {
        if (!_sessions.TryRemove(sessionId, out var wrapper))
        {
            // No live handle, but the journal may still hold an EXITED entry (the SDK shut the
            // session down and it is waiting for the retention sweep). Closing that chat is a
            // valid request and simply forgets it. A failed forget leaves the transcript on disk
            // and the entry listed: the kill can be retried.
            return await _journal.ForgetAsync(sessionId, ct);
        }

        try
        {
            await EndSessionAsync(sessionId, wrapper, ct);
            return true;
        }
        catch
        {
            // The live handle is already out of the map, whatever failed: the entry is exited
            // from here on, and a retried kill takes the no-handle path and just forgets it.
            _journal.MarkExited(sessionId);
            throw;
        }
    }

    /// <summary>
    /// Ends a live session whose wrapper the caller has already taken out of <see cref="_sessions"/>:
    /// the one teardown <c>copilot.kill</c> and the ephemeral cleanup share. Throws on a failed
    /// dispose or transcript delete; the caller marks the entry exited.
    /// </summary>
    private async Task EndSessionAsync(string sessionId, SessionWrapper wrapper, CancellationToken ct)
    {
        // A question the SDK is still awaiting an answer to would otherwise hold its handler
        // (and whatever the turn captured) for the life of the daemon — as OnSessionShutdown.
        Interlocked.Exchange(ref wrapper.PendingInputRequest, null)?.TrySetCanceled();
        // A killed session's waiting tool calls are refused, never left for a client to approve.
        wrapper.Permissions.ReleaseAll();

        if (wrapper.Session is { } session)
        {
            try { await session.AbortAsync().ConfigureAwait(false); }
            catch { /* best-effort abort before dispose */ }
            await session.DisposeAsync().ConfigureAwait(false);
        }

        // Send BEFORE forgetting: dropping the journal entry first would discard the exit
        // notification, which is exactly what the old owner-map ordering did. Marked exited
        // before the forget, because that deletes the transcript and the delete can be
        // rejected (a full store queue) or fail on disk: the entry must then say "exited", not "running" —
        // the SDK session is already disposed, and a running entry with no handle behind it
        // keeps the daemon alive (HasRunningAgents) and lists as live forever.
        SendToOwner(sessionId, "copilot.exited", new { sessionId });
        _journal.MarkExited(sessionId);
        await _journal.ForgetAsync(sessionId, ct);
        ServerLog.Log($"Copilot session killed: id={sessionId}");
    }

    /// <summary>
    /// The longest a one-shot (<c>/ai</c>) may live. Generous — an answer streams well inside it —
    /// and only reached by one nobody will ever close. Settable for tests, and by
    /// <c>BEAGLE_COPILOT_ONESHOT_MAX_SECONDS</c> so an end-to-end run can watch it happen.
    /// </summary>
    internal TimeSpan OneShotMaxLifetime { get; init; } = DefaultOneShotMaxLifetime();

    private static TimeSpan DefaultOneShotMaxLifetime() =>
        int.TryParse(Environment.GetEnvironmentVariable("BEAGLE_COPILOT_ONESHOT_MAX_SECONDS"), out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromMinutes(15);

    /// <summary>
    /// Ends a one-shot session whose turn is over. Whoever removes the wrapper first ends it: the
    /// page's own <c>copilot.kill</c> (sent on the same idle) or this; the other finds nothing.
    /// </summary>
    private async Task EndFinishedOneShotAsync(string sessionId, SessionWrapper wrapper)
    {
        if (!_sessions.TryRemove(new KeyValuePair<string, SessionWrapper>(sessionId, wrapper))) return;
        try
        {
            await EndSessionAsync(sessionId, wrapper, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _journal.MarkExited(sessionId);
            RpcErrorScrub.LogFault("copilot one-shot end", ex);
        }
    }

    /// <summary>Bound on ending a disconnecting client's one-shot sessions, so cleanup never hangs on the SDK.</summary>
    private static readonly TimeSpan EphemeralCleanupBound = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Ends the given sessions that are EPHEMERAL (<c>copilot.create {ephemeral: true}</c> — the
    /// one-shot <c>/ai</c>) and held by nobody, exactly as <c>copilot.kill</c> would. Anything else
    /// in the list is left alone. Returns how many were ended.
    /// </summary>
    private async Task<int> EndEphemeralSessionsAsync(IEnumerable<string> sessionIds)
    {
        var ending = new List<Task<bool>>();
        foreach (var sessionId in sessionIds)
        {
            if (!_sessions.TryGetValue(sessionId, out var wrapper) || !wrapper.Ephemeral) continue;
            if (_journal.OwnerOf(sessionId) is not null) continue; // reclaimed meanwhile
            if (!_sessions.TryRemove(new KeyValuePair<string, SessionWrapper>(sessionId, wrapper))) continue;
            ending.Add(EndOne(sessionId, wrapper));
        }
        if (ending.Count == 0) return 0;
        try
        {
            await Task.WhenAll(ending).WaitAsync(EphemeralCleanupBound).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            ServerLog.Log($"Copilot: ending {ending.Count} one-shot session(s) is taking longer than " +
                $"{EphemeralCleanupBound.TotalSeconds:0}s; continuing cleanup without waiting");
        }
        return ending.Count(t => t.IsCompletedSuccessfully && t.Result);

        async Task<bool> EndOne(string sessionId, SessionWrapper wrapper)
        {
            try
            {
                await EndSessionAsync(sessionId, wrapper, CancellationToken.None).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
            {
                _journal.MarkExited(sessionId);
                RpcErrorScrub.LogFault("copilot ephemeral cleanup", ex);
                return false;
            }
        }
    }

    private async Task HandleListModels(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        try
        {
            await EnsureClientStartedAsync();
            var models = await _client!.ListModelsAsync().ConfigureAwait(false);
            await client.WriteResponseAsync(request.Id, new
            {
                models = models.Select(m => new { id = m.Id, name = m.Name ?? m.Id }).ToArray()
            }, cancellationToken);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "copilot.listModels", ex,
                cancellationToken);
        }
    }

    private async Task HandleAuthStatus(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        try
        {
            await EnsureClientStartedAsync();
            var authStatus = await _client!.GetAuthStatusAsync().ConfigureAwait(false);
            await client.WriteResponseAsync(request.Id, new
            {
                status = authStatus.StatusMessage ?? "unknown",
                isAuthenticated = authStatus.IsAuthenticated
            }, cancellationToken);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "copilot.authStatus", ex,
                cancellationToken);
        }
    }

    private void WireSessionEvents(CopilotSession session, string sessionId, SessionWrapper wrapper)
        => session.On(evt => OnSessionEvent(sessionId, wrapper, evt));

    /// <summary>Test seam: delivers an SDK event to the id's live wrapper, as the session would.</summary>
    internal void RaiseSessionEventForTest(string sessionId, SessionEvent evt)
        => OnSessionEvent(sessionId, _sessions[sessionId], evt);

    /// <summary>Test seam: the session's copilot.created has gone out, as a successful create's has.</summary>
    internal void MarkCreatedForTest(string sessionId) => _surface.MarkCreated(sessionId);

    private void OnSessionEvent(string sessionId, SessionWrapper wrapper, SessionEvent evt)
    {
        try
        {
            switch (evt)
            {
                case AssistantMessageDeltaEvent delta:
                    wrapper.TurnInFlight = true;
                    SendToOwner(sessionId, "copilot.delta", new
                    {
                        sessionId,
                        content = delta.Data.DeltaContent ?? ""
                    });
                    break;

                case AssistantReasoningDeltaEvent reasoning:
                    SendToOwner(sessionId, "copilot.reasoning", new
                    {
                        sessionId,
                        content = reasoning.Data.DeltaContent ?? ""
                    });
                    break;

                case ToolExecutionStartEvent toolStart:
                {
                    var callId = toolStart.Data.ToolCallId ?? "";
                    var name = toolStart.Data.ToolName ?? "unknown";
                    if (!string.IsNullOrEmpty(callId))
                        wrapper.ToolCallIdToName[callId] = name;
                    SendToOwner(sessionId, "copilot.toolStart", new
                    {
                        sessionId,
                        toolCallId = callId,
                        toolName = name,
                        args = ""
                    });
                    break;
                }

                case ToolExecutionCompleteEvent toolDone:
                {
                    var doneCallId = toolDone.Data.ToolCallId ?? "unknown";
                    wrapper.ToolCallIdToName.TryRemove(doneCallId, out var doneName);
                    SendToOwner(sessionId, "copilot.toolComplete", new
                    {
                        sessionId,
                        toolCallId = doneCallId,
                        toolName = doneName ?? "unknown",
                        result = toolDone.Data.Result?.Content ?? ""
                    });
                    break;
                }

                case SessionCompactionStartEvent:
                    SendToOwner(sessionId, "copilot.compactionStart", new { sessionId });
                    break;

                case SessionCompactionCompleteEvent:
                    SendToOwner(sessionId, "copilot.compactionComplete", new { sessionId });
                    break;

                // One model call's tokens, cost and time (the chat's stats strip sums them), and
                // the account's quota as of that call — where a premium-request reset date lives.
                // Through the journal like every other notification, so a reattach rebuilds the
                // totals from the replay.
                case AssistantUsageEvent usage:
                    SendToOwner(sessionId, "copilot.usage", new
                    {
                        sessionId,
                        model = usage.Data.Model,
                        inputTokens = usage.Data.InputTokens,
                        outputTokens = usage.Data.OutputTokens,
                        cacheReadTokens = usage.Data.CacheReadTokens,
                        cacheWriteTokens = usage.Data.CacheWriteTokens,
                        cost = usage.Data.Cost,
                        durationMs = usage.Data.Duration,
                        quotaSnapshots = usage.Data.QuotaSnapshots,
                    });
                    break;

                // How full the context window is.
                case SessionUsageInfoEvent info:
                    SendToOwner(sessionId, "copilot.contextUsage", new
                    {
                        sessionId,
                        tokenLimit = info.Data.TokenLimit,
                        currentTokens = info.Data.CurrentTokens,
                    });
                    break;

                case SessionIdleEvent:
                    wrapper.TurnInFlight = false;
                    // B11: ends the open turn ('failed' if an error was reported against it), and
                    // the idle carries the state. An idle that ended nothing still goes out, with
                    // the version it already had, as it always did.
                    EndTurn(sessionId, wrapper, AgentTurnOutcomes.Done);
                    // A one-shot has had its one turn. Its page closes it on this idle — unless
                    // the page reloaded mid-answer: the GUI's bridge survives a reload, so no
                    // disconnect ever reaches CleanupClient, and the session would run on unseen.
                    // Off this callback: disposing the session from inside its own event
                    // dispatch would re-enter the SDK.
                    if (wrapper.Ephemeral) _ = Task.Run(() => EndFinishedOneShotAsync(sessionId, wrapper));
                    break;

                case SessionErrorEvent err:
                    // A turn-level error; the session itself is still usable, so this is
                    // reported, not treated as an exit.
                    // Security rule 3: the SDK's text names what it failed on (paths, tokens,
                    // endpoints). Logged here; the client gets the filter ACP's errors pass.
                    ServerLog.Log($"Copilot session {sessionId} error ({err.Data.ErrorType}): {err.Data.Message}");
                    // B11: noted against the open turn (errorReported, a new version); the turn
                    // stays open until the idle ends it, as 'failed'. The error carries the state.
                    var publicError = BeagleTerm.Acp.AcpService.PublicFailureText(
                        new InvalidOperationException(err.Data.Message ?? string.Empty));
                    wrapper.Turns.NoteFailure(a => SendToOwner(sessionId, "copilot.error", new
                    {
                        sessionId,
                        error = publicError,
                        turnState = a.State.ToWire(),
                    }), announceUnchanged: true);
                    break;

                case SessionShutdownEvent:
                    OnSessionShutdown(sessionId, wrapper);
                    break;
            }
        }
        catch (Exception ex)
        {
            ServerLog.Log($"Copilot event handler error for session {sessionId}: {ex.Message}");
        }
    }

    /// <summary>
    /// Records a notification in the session's transcript and delivers it to the attached client,
    /// in order, behind the created-gate (<see cref="AgentSurface.SendGated"/>). A detached session
    /// keeps buffering so a reconnecting GUI is replayed the stream it missed. Never fanned out to
    /// other clients.
    /// </summary>
    private void SendToOwner(string sessionId, string method, object payload)
        => _surface.SendGated(sessionId, method, payload);

    /// <summary>
    /// B11: begins a turn when none is open, announcing it as <c>copilot.turnBegan</c>. The
    /// announcement is queued under the turn state's lock and sent outside it, onto the session's
    /// ordered chain, so it precedes the turn's content. Never called from a delta: a stray delta
    /// after an idle would begin a turn nothing ends.
    /// </summary>
    private void BeginTurn(string sessionId, SessionWrapper wrapper)
        => wrapper.Turns.Begin(uncertain: false, a => SendToOwner(sessionId, "copilot.turnBegan",
            new { sessionId, turnState = a.State.ToWire() }));

    /// <summary>B11: ends the open turn and sends <c>copilot.idle</c> with the state, whether or not one was open.</summary>
    private void EndTurn(string sessionId, SessionWrapper wrapper, string outcome)
        => wrapper.Turns.End(outcome, a => SendToOwner(sessionId, "copilot.idle",
            new { sessionId, turnState = a.State.ToWire() }), announceUnchanged: true);

    /// <summary>Test seam: the session's turn state.</summary>
    internal AgentTurnSnapshot? TurnStateForTest(string sessionId)
        => _sessions.TryGetValue(sessionId, out var w) ? w.Turns.Snapshot() : null;

    /// <summary>Lists every Copilot session on this host, attached or detached.</summary>
    private async Task HandleList(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var sessions = _journal.List().Select(s => new
        {
            sessionId = s.SessionId,
            model = s.Command,
            attached = s.Attached,
            exited = s.Exited,
            created = s.Created,
            lastActivity = s.LastActivity,
            bufferedNotifications = s.BufferedNotifications,
            droppedNotifications = s.DroppedNotifications,
            recovered = s.Recovered,
            transcriptKept = s.TranscriptKept,
            recoveredFromDaemonInstanceId = s.RecoveredFromDaemonInstanceId,
            agentSessionId = s.AgentSessionId,
            // B11. Null when no live session backs the entry (exited, recovered).
            turnState = _sessions.TryGetValue(s.SessionId, out var live) ? live.Turns.Snapshot().ToWire() : null,
        }).ToList();

        // See AcpRpcHandler.HandleList.
        await client.WriteResponseAsync(request.Id,
            new { sessions, daemonInstanceId = SessionServer.InstanceId }, cancellationToken);
    }

    /// <summary>
    /// Reclaims a surviving Copilot session for the calling client and replays what it missed.
    /// The response precedes the replay so the GUI has bound the sessionId first.
    /// </summary>
    private async Task HandleAttach(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var sessionId = request.GetStringParam("sessionId");
        if (string.IsNullOrEmpty(sessionId))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionId' parameter", cancellationToken);
            return;
        }

        // The chat's resume record (ProgramResumeStore), what a recovered chat's Resume runs.
        var resume = await ProgramResumeStore.WireForAsync(_journal.Store, sessionId, cancellationToken);
        await _surface.AttachAsync(client, request, sessionId,
            response: v => new
            {
                sessionId,
                correlationId = v.CorrelationId,
                model = v.Summary.Command,
                exited = v.Summary.Exited,
                recovered = v.Summary.Recovered,
                recoveredFromDaemonInstanceId = v.Summary.RecoveredFromDaemonInstanceId,
                replayCount = v.Summary.BufferedNotifications,
                droppedNotifications = v.Summary.DroppedNotifications,
            },
            // What is live NOW, after the history — the same closing statement acp.attach makes. A
            // recovered transcript replays like a live one, so without this the chat has no way to
            // learn that the agent it just watched talk is gone with a previous daemon. Read when it
            // is written: a session that exited while its backlog replayed is not running.
            attached: v =>
            {
                var now = v.Summary;
                _sessions.TryGetValue(sessionId, out var live);
                return new
                {
                    sessionId,
                    correlationId = v.CorrelationId,
                    exited = now.Exited,
                    recovered = now.Recovered,
                    recoveredFromDaemonInstanceId = now.RecoveredFromDaemonInstanceId,
                    // A turn the reattaching window did not start is still a turn: without these the
                    // composer opened mid-answer, with no Stop, and took a second prompt (acp.attached
                    // has carried the same pair since its own version of this bug).
                    busy = !now.Exited && live is { TurnInFlight: true },
                    pendingInput = !now.Exited && live is not null
                        && Volatile.Read(ref live.PendingInputRequest) is not null,
                    // What a Resume must name: the SDK's id for the conversation, which is not this
                    // entry's key once the chat has been resumed before.
                    agentSessionId = now.AgentSessionId,
                    // The resume record, when the chat has one: Resume runs it, its absence is Start over.
                    resume,
                    // The replay just re-sent every copilot.permissionRequest this chat ever raised,
                    // answered or not. These are the ones still waiting: the client re-presents
                    // exactly these, and the replayed history decides nothing. Read here, inside
                    // the replay window, so a request opened after it is flushed live behind it.
                    pendingPermissions = !now.Exited && live is not null
                        ? live.Permissions.Snapshot().Select(p => AgentPermissionPrompts.ToPayload(sessionId, p)).ToArray()
                        : Array.Empty<object>(),
                    // B11: the snapshot the page baselines this chat's turns on, after the replay.
                    turnState = live?.Turns.Snapshot().ToWire(),
                    // A recovered chat a replace cut off: whether it comes back by itself (ShutdownLedger).
                    continuable = now.Recovered ? Ledger?.Peek(Shutdown.LedgerKinds.ChatId(Shutdown.LedgerKinds.Copilot, sessionId))?.Wire() : null,
                };
            }, cancellationToken);
    }

    /// <summary>
    /// Releases the Copilot sessions a disconnecting client owned, leaving them ALIVE — the tmux
    /// contract (<c>.claude/rules/tmux-architecture.md</c>). This used to dispose them, so a GUI
    /// reload discarded an in-flight Copilot conversation.
    ///
    /// <para>
    /// The exception is an EPHEMERAL session (the one-shot <c>/ai</c>): nothing records it on a
    /// desktop or restores it, so detached it could only run on unseen until the daemon restarted
    /// — one leaked SDK session per interrupted <c>/ai</c>. Those are ended, as <c>copilot.kill</c>
    /// ends them. Ownership is not lifetime only where something can come back for the session.
    /// </para>
    /// </summary>
    public async Task CleanupClient(string clientId)
    {
        var released = _journal.DetachClient(clientId);
        if (released.Count == 0) return;
        var ended = await EndEphemeralSessionsAsync(released);
        ServerLog.Log($"Copilot: detached {released.Count - ended} session(s) from a disconnecting client " +
            $"(they stay alive) and ended {ended} one-shot session(s)");
    }

    /// <summary>Drops sessions whose agent exited longer ago than <paramref name="cutoff"/>.</summary>
    internal int PruneExitedSessions(DateTime cutoff) => _journal.PruneExited(cutoff);

    /// <summary>A detached-but-running chat keeps the daemon alive — see SessionServer.CheckIdle.</summary>
    internal bool HasRunningAgents => _journal.HasRunningSessions();

    private static readonly TimeSpan ClientStartTimeout = TimeSpan.FromSeconds(60);

    private async Task EnsureClientStartedAsync()
    {
        if (_client != null) return;

        await _clientLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_client != null) return;

            var cliPath = ResolveCopilotCliPath();
            var options = cliPath != null ? new CopilotClientOptions { CliPath = cliPath } : null;
            var copilotClient = new CopilotClient(options);
            try
            {
                // Bounded: a CLI that hangs at startup (an auth prompt nobody can see, a wedged
                // update check) held _clientLock forever, and with it every later copilot.create,
                // resume and model list — each heartbeating as "still working" with nothing a user
                // could cancel. A timeout fails the request; the next one tries a fresh start.
                await copilotClient.StartAsync().WaitAsync(ClientStartTimeout).ConfigureAwait(false);
                _client = copilotClient;
            }
            catch
            {
                try { await copilotClient.DisposeAsync().ConfigureAwait(false); }
                catch (Exception disposeError) { RpcErrorScrub.LogFault("copilot client dispose after failed start", disposeError); }
                throw;
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Failed to start Copilot client. Ensure the GitHub Copilot CLI is installed and authenticated. Error: {ex.Message}", ex);
        }
        finally
        {
            _clientLock.Release();
        }
    }

    private static string? ResolveCopilotCliPath()
    {
        var envPath = Environment.GetEnvironmentVariable("BEAGLE_COPILOT_PATH");
        if (!string.IsNullOrEmpty(envPath) && File.Exists(envPath))
            return envPath;

        var exeName = OperatingSystem.IsWindows() ? "copilot.exe" : "copilot";
        var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);
        foreach (var dir in pathDirs)
        {
            var candidate = Path.Combine(dir, exeName);
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    private static string BuildSystemMessage(string? additionalContext)
    {
        const string baseMessage = """
            You are a PowerShell expert assistant running inside BeagleTerm, a modern PowerShell terminal.
            The user is working in a PowerShell 7.5 terminal on their local machine.
            When suggesting commands, prefer PowerShell cmdlets over Unix aliases.
            When showing code, use PowerShell syntax.
            Be concise and practical. When suggesting a command, format it as a code block so the user can easily copy it.
            """;

        if (!string.IsNullOrWhiteSpace(additionalContext))
            return $"{baseMessage}\n\nAdditional context:\n{additionalContext}";

        return baseMessage;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        var sessions = _sessions.Values.ToList();
        _sessions.Clear();

        foreach (var wrapper in sessions)
        {
            Interlocked.Exchange(ref wrapper.PendingInputRequest, null)?.TrySetCanceled();
            wrapper.Permissions.ReleaseAll();
            if (wrapper.Session is { } session)
            {
                try { await session.AbortAsync().ConfigureAwait(false); }
                catch { /* best-effort */ }

                try { await session.DisposeAsync().ConfigureAwait(false); }
                catch { /* best-effort */ }
            }
        }

        if (_client != null)
        {
            try { await _client.DisposeAsync().ConfigureAwait(false); }
            catch { /* best-effort */ }
            _client = null;
        }

        _clientLock.Dispose();
    }

    /// <summary>What a stop or replace cuts off, kept for the daemon that comes next (<see cref="Shutdown.ShutdownLedger"/>).</summary>
    internal Shutdown.ShutdownLedger? Ledger { get; set; }

    /// <summary>
    /// The live chats as the ledger records them at a stop or replace: working, waiting on the user (a permission or an
    /// input request), or idle — and the SDK's conversation id, which the resume names. One-shots are not chats.
    /// </summary>
    internal IReadOnlyList<Shutdown.LedgerTerminal> LiveChats()
    {
        var rows = new List<Shutdown.LedgerTerminal>();
        foreach (var s in _journal.List())
        {
            if (s.Exited || s.Recovered || !_sessions.TryGetValue(s.SessionId, out var live) || live.Ephemeral) continue;
            var state = live.TurnInFlight ? ActivityClassifier.Working
                : Volatile.Read(ref live.PendingInputRequest) is not null || live.Permissions.Snapshot().Count > 0 ? ActivityClassifier.NeedsInput
                : ActivityClassifier.Idle;
            rows.Add(new Shutdown.LedgerTerminal(Shutdown.LedgerKinds.ChatId(Shutdown.LedgerKinds.Copilot, s.SessionId), state,
                Shutdown.LedgerKinds.Copilot, null)
            {
                Kind = Shutdown.LedgerKinds.Copilot,
                ConversationKey = Shutdown.LedgerKinds.Conversation(Shutdown.LedgerKinds.Copilot, s.AgentSessionId ?? s.SessionId),
                Chat = true,
                // The SDK resumes any conversation by id (ResumeSessionAsync).
                Resumable = true,
            });
        }
        return rows;
    }

    private sealed class SessionWrapper(string id)
    {
        public string Id { get; } = id;
        public CopilotSession? Session { get; set; }
        /// <summary>A one-shot (<c>/ai</c>): ended, not detached, when its client disconnects.</summary>
        public bool Ephemeral { get; init; }
        /// <summary>How tool permission requests are answered. <see cref="AgentPermissionMode.Ask"/> unless the create opted out.</summary>
        public AgentPermissionMode PermissionMode { get; init; }
        /// <summary>Tool permission requests waiting for the user's answer.</summary>
        public AgentPermissionPrompts Permissions { get; } = new();
        public TaskCompletionSource<UserInputResponse>? PendingInputRequest;
        /// <summary>A prompt has been sent and the SDK has not reported idle since.</summary>
        public volatile bool TurnInFlight;
        /// <summary>The daemon's count of this session's turns (B11).</summary>
        public AgentTurnState Turns { get; } = new();
        public readonly ConcurrentDictionary<string, string> ToolCallIdToName = new();
    }
}
