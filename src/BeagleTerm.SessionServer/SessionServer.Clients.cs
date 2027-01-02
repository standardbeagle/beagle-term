using System.Net.Sockets;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>A client's connection from accept to clean-up, and its requests: dispatch, the drain's refusals, and the server's own methods.</summary>
public sealed partial class SessionServer
{
    /// <summary>The places its connections hold: a window's are never taken by programs.</summary>
    private readonly ClientPlaces _places = new();

    /// <summary>Test seam: the places in use.</summary>
    internal ClientPlaces PlacesForTest => _places;

    /// <summary>
    /// Starts the accept loop over the bound listener. The server lifetime is made once and kept across a re-bind
    /// (ReclaimEndpointAsync), so clients connected before it stay under the token DisposeAsync cancels.
    /// </summary>
    private void StartAccepting()
    {
        _acceptCts ??= new CancellationTokenSource();
        _listenCts?.Dispose();
        _listenCts = CancellationTokenSource.CreateLinkedTokenSource(_acceptCts.Token);
        _acceptTask = AcceptLoopAsync(_listenCts.Token, _acceptCts.Token);
    }

    private async Task AcceptLoopAsync(CancellationToken listening, CancellationToken cancellationToken)
    {
        while (!listening.IsCancellationRequested)
        {
            var arrived = false; // the room taken for the next connection is that connection's
            try
            {
                await _places.ArriveAsync(listening);
                arrived = true;
                var clientSocket = await _listener!.AcceptAsync(listening);
                // The socket's directory keeps other users out; this checks the connection itself (Windows: the
                // peer's process token). The rule is WhyRefuseClient's.
                if (_listener.AddressFamily == AddressFamily.Unix && LocalDaemonProof.WhyRefuseClient(clientSocket, () => PrivateDirectory.IsOpenToOthers(Path.GetDirectoryName(_socketPath)!)) is { } notUs)
                {
                    ServerLog.Log($"Refusing a client: {notUs}");
                    try { clientSocket.Dispose(); } catch (ObjectDisposedException) { }
                    continue;
                }
                var client = new ServerClient(clientSocket) { Callers = _callers };
                client.Place = _places.Enter(none => _ = RefuseSilentAsync(client, none));
                arrived = false;

                if (_clients.TryAdd(client.Id, client))
                {
                    NoteClientConnected();
                    _ = HandleClientAsync(client, cancellationToken).ContinueWith(t =>
                    {
                        if (t.IsFaulted)
                        {
                            Console.Error.WriteLine(
                                $"Client {client.Id} error: {t.Exception?.InnerException?.Message}");
                        }
                    }, TaskScheduler.Default);
                }
                else
                {
                    client.Place.Dispose();
                    await client.DisposeAsync();
                }
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception) when (listening.IsCancellationRequested) { break; } // the listener was closed under us
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Accept error: {ex.Message}");
            }
            finally
            {
                if (arrived) _places.NobodyArrived();
            }
        }
    }

    /// <summary>
    /// Ends a connection that never said anything and that there is no place for. It asked nothing, so there is no id to
    /// answer: it is told why in a notification. Disposing it ends its read loop, which cleans up as for any other.
    /// </summary>
    private static async Task RefuseSilentAsync(ServerClient client, NoPlace none)
    {
        ServerLog.Log($"No place for client {client.Id[..8]}, which has said nothing: {none.Message}");
        try
        {
            await client.WriteLineAsync(JsonRpcProtocol.SerializeNotification("server.clientLimitReached",
                new { message = none.Message, maxClients = none.Limit }), CancellationToken.None);
        }
        catch { /* best effort: it is closed either way */ }
        finally { await client.DisposeAsync(); }
    }

    /// <summary>
    /// Registers a stream-backed client and processes it. Used by in-process test harnesses.
    /// </summary>
    internal async Task HandleStreamClientAsync(ServerClient client, CancellationToken cancellationToken)
    {
        client.Callers ??= _callers;
        _clients.TryAdd(client.Id, client);
        await HandleClientAsync(client, cancellationToken);
    }

    private async Task HandleClientAsync(ServerClient client, CancellationToken cancellationToken)
    {
        // Lambda, not a method group: ServerLog.Log's [CallerMemberName] parameter makes it a
        // two-arg method that no Action<string> can bind to.
        var scheduler = new ClientDispatchScheduler(msg => ServerLog.Log(msg), _dispatchCapacity);
        // A local client is trusted from its first byte (see the auto-auth in DispatchAsync for
        // why that is safe), so say so BEFORE the first read. The ordering key is computed at read
        // time, and an unauthenticated client's requests all go on the shared "auth" chain: with
        // the flag set only inside DispatchAsync, a connection's first request was never on its
        // own stream's chain, and the next request for the same session could overtake it.
        if (_localMode) client.SetAuthenticated();
        // Two tokens, two meanings, and the split is the tmux contract:
        //  * cancellationToken is the SERVER lifetime. Handlers receive it, so a client
        //    disconnect never cancels work a session already owns — an acp.create released from a
        //    mid-handshake, a file.write in File.WriteAllBytesAsync, an sm.stop halfway through.
        //    Cancelling a handler here is how a chat the user launched got rolled back instead of
        //    detached (73e2476).
        //  * disconnect is the CONNECTION gate. The scheduler uses it, so a request that was
        //    admitted but never STARTED (still queued behind another on its chain, or waiting for
        //    a slot) is dropped when the client goes away.
        using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // A third, narrower token: one request the client has abandoned ($/cancelRequest). Only
        // side-effect-free reads get one; see ClientRequestCancellations.
        var cancellations = new ClientRequestCancellations();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await client.ReadLineAsync(cancellationToken);
                if (line is null) break; // EOF, cancellation, faulted socket, or I/O error

                var request = JsonRpcProtocol.TryParseRequest(line);
                if (request is null)
                {
                    // A single malformed line (e.g. a truncated frame from a flaky SSH exec channel)
                    // must NOT tear down the whole connection and dispose all its session state.
                    // Reply with a JSON-RPC parse error and keep serving this client.
                    await client.WriteErrorAsync(null, JsonRpcProtocol.ParseError,
                        "Parse error", cancellationToken);
                    continue;
                }

                // On the read loop, before anything is started for it: a request without a place has done nothing.
                if (client.Place?.For(request, client.IsAuthenticated) is { } none)
                {
                    ServerLog.Log($"No place for client {client.Id[..8]} ({request.Method}): {none.Message}");
                    await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, none.Message, none.Data, cancellationToken);
                    if (client.Place.Kind == PlaceKind.Arriving) break;
                    continue;
                }

                // Handled on the read loop itself, never queued: a cancel that waited on the chain
                // of the request it cancels would arrive after that request had already run.
                if (request.Method == ClientRequestCancellations.CancelMethod)
                {
                    cancellations.Cancel(request);
                    continue;
                }
                // The same: it says when the next output may be written.
                if (request.Method == OutputTurns.ReceivedMethod)
                {
                    client.HeardReceived(request);
                    continue;
                }

                if (request.Method is "process.input" or "session.input" or "acp.input") _idleTrim?.Typed();

                // NOT awaited: this loop is the only reader of the connection, so awaiting a
                // handler here made every slow request block the ones behind it — an agent turn
                // waiting on a rate-limited API held up a new tab's sm.connect until the client's
                // own deadline killed it. The scheduler keeps order where order is meaningful
                // (a PTY's keystrokes, a session's command queue, one agent conversation) and
                // lets unrelated streams proceed. See ClientDispatchScheduler.
                var orderingKey = DispatchOrdering.KeyFor(request, client.IsAuthenticated,
                    _managerRegistry.IndexKeyOf);
                // The heartbeat starts HERE, at enqueue, not inside DispatchAsync. A request that
                // is queued behind another on the same ordering key has not started running, and
                // it is exactly as slow from the client's side as one that has — but a heartbeat
                // begun at dispatch time is silent for the whole wait, so the client's silence
                // deadline fails a request on a perfectly healthy daemon. That is the very bug
                // RequestProgress exists to prevent, relocated from per-client to per-chain when
                // ClientDispatchScheduler landed. "Deadlines are on silence, not duration" only
                // holds if the daemon is never silent while it owes an answer. The heartbeat dies
                // with the connection (disconnect token): nobody is listening after a disconnect.
                var progress = RequestProgress.Begin(client, request, disconnect.Token);
                var abandon = cancellations.Begin(request, cancellationToken);
                // A wait nobody is left to hear ends with the connection: it kept its execution slot for up to an hour.
                var handlerToken = abandon?.Token
                    ?? (DispatchOrdering.EndsWithItsConnection(request.Method) ? disconnect.Token : cancellationToken);
                Func<ValueTask>? cleanup = progress is null && abandon is null ? null : async () =>
                {
                    cancellations.End(request, abandon);
                    if (progress is not null) await progress.DisposeAsync();
                };
                try
                {
                    // A request the scheduler has no room for is ANSWERED (a scrubbed busy error
                    // echoing its id) and the loop goes on reading. It used to surface as an
                    // exception that ended this loop, which disconnected the client — and with it
                    // released every session it held — because one stream was backed up.
                    //
                    // An abandoned request is skipped when it reaches the head of its chain rather
                    // than dropped from the chain: the requests behind it still wait for the ones
                    // ahead of it, so cancelling cannot reorder a stream.
                    await scheduler.RunAsync(orderingKey,
                        () => abandon is { IsCancellationRequested: true }
                            ? Task.CompletedTask
                            : DispatchAsync(client, request, handlerToken, progress),
                        disconnect.Token, cleanup, line.Length,
                        onBusy: () => ReplyBusyAsync(client, request, disconnect.Token),
                        bypassExecutionSlot: DispatchOrdering.IsByteStreamInput(request.Method),
                        serverSlots: _dispatchCapacity.SlotsFor(client.Place?.Kind));
                }
                catch
                {
                    if (cleanup is not null) await cleanup();
                    throw;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Server teardown; the finally does the rest.
        }
        finally
        {
            // Release, do not cancel. Cancelling the disconnect token drops queued-not-started
            // requests; the handlers already running hold the server token and finish here. The
            // drain is how cleanup waits for them before it tears their sessions down — bounded,
            // so one wedged handler delays the cleanup rather than preventing it.
            // First of all, before the drain: from here this client holds nothing a live client
            // should be refused for (ServerClient.IsLiveHolder).
            if (client.BeforeReadLoopEndedForTest is { } hold) await hold();
            client.MarkReadLoopEnded();
            await disconnect.CancelAsync();
            ClientDisconnectObservedForTest?.Invoke();
            await scheduler.DrainAsync(TimeSpan.FromSeconds(5));
            await CleanupDisconnectedClientAsync(client);
        }
    }

    /// <summary>
    /// Test seam: when set, invoked as an extra cleanup step so a test can force a faulting step
    /// and verify the rest of the sequence still runs. Production leaves this null.
    /// </summary>
    internal Action? ClientCleanupFaultHookForTest { get; set; }

    /// <summary>
    /// Lets go of everything a disconnected client owned, then deregisters and disposes it.
    ///
    /// <para>
    /// "Lets go of" is doing real work in that sentence, because the steps below split two ways
    /// and the split is the whole tmux contract:
    /// </para>
    /// <list type="bullet">
    /// <item><b>Released, still alive</b> — PTY sessions, reattachable session managers, PTY
    /// processes, agent chats. The client reclaims them on reconnect. Closing any of these here
    /// is the bug this file has already shipped twice.</item>
    /// <item><b>Destroyed</b> — filetree watchers, DB connections, <c>net.watch</c> pollers, and
    /// non-reattachable <c>ps.*</c> session managers. These belong to the CONNECTION, have no
    /// reattach story, and leak if left.</item>
    /// </list>
    /// <para>
    /// Every step is fault-isolated. This runs from a <c>finally</c> on the most failure-prone
    /// path in the app (VPN drop, GUI crash) — precisely when a teardown is most likely to throw —
    /// and an escaping exception would skip all later steps, leaving the client in the registry
    /// with its socket undisposed and the idle-shutdown clock never restarted. It would also mask
    /// the original disconnect exception. A step that fails is logged and the sequence continues.
    /// </para>
    /// </summary>
    internal async Task CleanupDisconnectedClientAsync(ServerClient client)
    {
        // Said BEFORE any step runs. A handler can outlive the bounded drain that precedes this
        // (an sm.connect building a cold runspace takes longer than the drain waits), and what it
        // registers after the steps below have walked this client's holdings is seen by none of
        // them. Such a handler reads this and releases what it just took — see
        // SmRpcHandler.ReleaseIfClientIsGone.
        client.MarkDisconnectCleanupStarted();

        // Detach from any sessions this client was attached to
        RunCleanupStep("session.detach", () => _sessionHandler.DetachClient(client.Id));

        // NOT "dispose all session managers", which is what this comment used to say: a
        // reattachable SM (one with a ConnectionUri) is kept alive and merely marked
        // disconnected, so a reconnect recovers its cwd/env/history. Only non-reattachable
        // ps.* managers are disposed. See PsRpcHandler.CleanupClient.
        RunCleanupStep("ps", () => _psHandler.CleanupClient(client.Id));

        // Release — never close — this client's agent chats. They keep running detached, exactly
        // like its PTY sessions and PTY processes, and it reclaims them with acp.attach
        // on reconnect. See .claude/rules/tmux-architecture.md.
        RunCleanupStep("modules", () => _smRuntimeHandler.CleanupClient(client.Id));
        RunCleanupStep("acp", () => _acpHandler.CleanupClient(client.Id));

        // Also a release, for the same reason: this drops the client's OWNERSHIP claims so a
        // later process.exited is not addressed to a dead connection, and deliberately leaves
        // the process index intact so the processes stay resolvable for process.attach.
        RunCleanupStep("process", () => _processHandler.CleanupClient(client.Id));
        RunCleanupStep("operation", () => _operationHandler.CleanupClient(client.Id));
        RunCleanupStep("check", () => _checkHandler.CleanupClient(client.Id));
        RunCleanupStep("events", () => _eventHandler.CleanupClient(client.Id));
        RunCleanupStep("desktop", () => _desktopHandler.CleanupClient(client.Id));
        // After "desktop", which takes a window off the list of those that can be asked: what this gives back goes to another.
        RunCleanupStep("fleet", () => _fleetHandler.CleanupClient(client.Id));
        RunCleanupStep("msg", () => _messageHandler.CleanupClient(client.Id));
        RunCleanupStep("provenance", () => _provenanceHandler.CleanupClient(client.Id));
        RunCleanupStep("smartcd", () => _smartCdHandler.CleanupClient(client.Id));
        RunCleanupStep("browser", () => _browserWatchHandler.CleanupClient(client.Id));
        RunCleanupStep("surface", () => _surfaceHandler.CleanupClient(client.Id));
        RunCleanupStep("project", () => _projectHandler.CleanupClient(client.Id));
        RunCleanupStep("backlog", () => _backlogHandler.CleanupClient(client.Id));
        RunCleanupStep("proof", () => _proofHandler.CleanupClient(client.Id));
        RunCleanupStep("notice", () => _noticeHandler.CleanupClient(client.Id));
        RunCleanupStep("status", () => _statusHandler.CleanupClient(client.Id));
        RunCleanupStep("actions", () => _uiActionHandler.CleanupClient(client.Id));
        RunCleanupStep("inbox", () => _inboxFollow?.CleanupClient(client.Id));
        RunCleanupStep("secret", () => _secretHandler.CleanupClient(client.Id));
        RunCleanupStep("webdevice", () => _webDeviceHandler.CleanupClient(client.Id));
        RunCleanupStep("formats", () => _formatsHandler.CleanupClient(client.Id));

        // Ownership is not the whole of it: the PTY itself is still bound to this (now dead)
        // client, and while it is, the state says Running — which process.attach cannot come
        // back from. Detaching here is what makes a restored terminal reconnect instead of
        // rendering empty forever.
        RunCleanupStep("process.detach", () => _processHandler.DetachClientProcesses(client));

        // Destroyed from here down. A net.watch poller belongs to the connection that asked for
        // it — there is nothing to reattach to, and an unstopped one polls forever.
        RunCleanupStep("net", () => _netHandler.CleanupClient(client.Id));

        // Tear down any filetree watches this client opened (disposes their FileSystemWatchers
        // and event subscriptions) so a dropped connection leaks nothing.
        RunCleanupStep("filetree", () => _capabilities.FileTree.CleanupClient(client.Id));
        RunCleanupStep("db", () => _capabilities.Db.CleanupClient(client.Id));

        if (ClientCleanupFaultHookForTest is { } faultHook)
            RunCleanupStep("test-fault-hook", faultHook);

        // The deregister/dispose tail must run even when a step above failed, or the client leaks.
        RunCleanupStep("deregister", () =>
        {
            _clients.TryRemove(client.Id, out _);
            client.Place?.Dispose();
            NoteClientDisconnected();
        });
        await RunCleanupStepAsync("dispose", () => client.DisposeAsync().AsTask());
    }

    private static void RunCleanupStep(string step, Action action)
    {
        try { action(); }
        catch (Exception ex) { LogCleanupFault(step, ex); }
    }

    private static async Task RunCleanupStepAsync(string step, Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { LogCleanupFault(step, ex); }
    }

    private static void LogCleanupFault(string step, Exception ex) =>
        ServerLog.Log($"Client cleanup step '{step}' threw: {ex.GetType().Name}: {ex.Message}");

    /// <summary>
    /// Test seam: when set, invoked at the top of the dispatch try-block so a test can force a
    /// handler-style fault and verify the top-level safety-net catch scrubs it. Production leaves
    /// this null (a single null-check on the dispatch path).
    /// </summary>
    internal Func<JsonRpcRequest, Task>? DispatchFaultHookForTest { get; set; }

    /// <summary>
    /// Test seam: invoked in the client teardown <c>finally</c> just before the disconnect token
    /// is cancelled. A test uses it to know the daemon has observed EOF — and therefore that any
    /// in-flight handler is about to have its connection-scoped cancellation raised — without
    /// racing the read loop. Production leaves this null.
    /// </summary>
    internal Action? ClientDisconnectObservedForTest { get; set; }

    /// <summary>
    /// Server-wide dispatch capacity (execution slots + retained request text), shared by this
    /// daemon's clients only. An instance member on purpose: it was static, so every in-process
    /// test daemon drew from one pool.
    /// </summary>
    private readonly DispatchCapacity _dispatchCapacity = new();

    /// <summary>Test seam: execution slots that waiting programs hold.</summary>
    internal int WaitSlotsHeldForTest => DispatchCapacity.DefaultMaxExecuting - _dispatchCapacity.WaitSlots.CurrentCount;

    private Task ReplyBusyAsync(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        ServerLog.Log($"!! busy: {request.Method} id={request.Id} client={client.Id[..8]} not admitted");
        // The user hears of a dropped notification from the host's notice (HostNotices.Busy), written off the read loop.
        if (request.IsNotification && _hostNotices is { } notices)
        {
            var method = request.Method;
            ThreadPool.QueueUserWorkItem(_ => notices.Busy(method));
        }
        // A notification carries no id, so an error REPLY would name nothing — but sending
        // nothing is how a refused keystroke or permission answer died silently. Answer with a
        // notification of its own so the GUI can say what was dropped and why.
        return request.IsNotification
            ? client.WriteLineAsync(JsonRpcProtocol.SerializeNotification("server.busy",
                new { method = request.Method }), cancellationToken)
            : client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError,
                ClientDispatchScheduler.BusyMessage, new { reason = ClientDispatchScheduler.BusyReason }, cancellationToken);
    }

    /// <param name="progress">
    /// The heartbeat for this request, already ticking since it was ENQUEUED (see
    /// <see cref="HandleClientAsync"/>). Passed in rather than started here so a request waiting
    /// behind a chain is not silent. Null means "nobody started one" — the direct-call test seam
    /// and any future in-process caller — in which case one is started here so the behaviour
    /// degrades to the old dispatch-time heartbeat rather than to no heartbeat at all.
    /// </param>
    internal async Task DispatchAsync(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken, RequestProgress? progress = null)
    {
        // Don't log high-frequency input. The line carries method and id only, never params, so
        // this is about noise: process.input is the production keystroke path (inline PTYs,
        // /claude) and was writing one line per keystroke.
        // Flow-control acks arrive many times a second under a flood: same treatment.
        if (request.Method is not "session.input" and not "process.input"
            and not "process.ackOutput")
            ServerLog.Log($"<< {request.Method} id={request.Id} client={client.Id[..8]}");

        // Take ownership of the enqueue-time heartbeat (or start one if this is a direct call),
        // and dispose it on EVERY exit from dispatch — the auth rejection below included, which a
        // heartbeat declared further down would have leaked a ticker for.
        await using var heartbeat = progress ?? RequestProgress.Begin(client, request, cancellationToken);

        // In local mode all clients are trusted — auto-authenticate on first request.
        // LOAD-BEARING: this skips the auth handshake entirely, so it is only safe while the local
        // transport is reachable solely by this user (a user-private named pipe / unix socket at a
        // per-user path). If the local endpoint ever becomes a shared TCP port or a world-accessible
        // socket, this auto-auth must be gated on a peer-identity / credential check first.
        if (_localMode && !client.IsAuthenticated)
            client.SetAuthenticated();

        // Auth-first: reject all methods except "auth" and "health" before authentication
        if (!client.IsAuthenticated && request.Method is not "auth" and not "health")
        {
            if (!request.IsNotification)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.AuthRequired,
                    "Authentication required. Call 'auth' first.", cancellationToken);
            }
            return;
        }

        // A daemon draining for a replace starts no new work (DrainPolicy): the request is refused with the plan id, and
        // the window's backend holds it for the replacement. Checked after auth — an unauthenticated caller learns nothing.
        if (await RefuseIfDrainingAsync(client, request, cancellationToken)) return;

        // Taking terminals over by live upgrade: no answer before it has them all.
        if (!await WaitForAdoptionAsync(client, request, cancellationToken)) return;

        // Just adopted by live upgrade: the session managers the terminals belong to are still being rebuilt.
        await WaitForHandoverRebuildAsync(request);

        // From a terminal whose program is already running and which is not listed yet.
        await ProcessTokens.WhenStartedAsync(ProcessTokens.ProcessOf(request.GetStringParam(ProcessTokens.Param)), cancellationToken);

        try
        {
            if (DispatchFaultHookForTest is { } faultHook) await faultHook(request);
            if (HostWorkGuard.RefusalFor(request, HostWorkRefusalOf) is { } refusal)
            {
                if (!request.IsNotification)
                    await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, refusal,
                        new { code = BeagleTerm.Pty.Transport.HostWorkUnavailableException.Code }, cancellationToken);
                return;
            }
            // While this daemon hands over, a request that changes what it hands over is served by whichever daemon serves next.
            var rule = HandoverRuleOf(request);
            await _handoverGate.RunAsync(rule, request.Method,
                () => ServeAsync(client, request, cancellationToken),
                () => PassOnAsync(client, request, rule, cancellationToken),
                () => RefuseUpgradingAsync(client, request, cancellationToken));
            // A remote window (the phone client) is counted once per connection, after it declared itself.
            _telemetryHandler.NoteClient(client);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Server shutdown or client teardown — let the read loop unwind and clean up.
            throw;
        }
        catch (Exception ex)
        {
            // A handler faulted on a single request (bad params, transient IO, a bug). Surface it
            // as a JSON-RPC error and keep the connection alive — one malformed request must not
            // tear down every session attached to this client (tmux-style detach on crash).
            ServerLog.Log($"!! dispatch error method={request.Method} id={request.Id} " +
                $"client={client.Id[..8]}: {ex.GetType().Name}: {ex.Message}");
            _telemetryHandler.NoteError(ex);
            if (!request.IsNotification)
            {
                // Opaque public message only — raw detail (paths, IO internals) stays in ServerLog.
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                    RpcErrorScrub.PublicInternalError, cancellationToken);
            }
        }
    }

    /// <summary>The request itself, by the method that names it.</summary>
    private async Task ServeAsync(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        switch (request.Method)
        {
            case "health":
                await HandleHealth(client, request, cancellationToken);
                break;
            case "auth":
                await HandleAuth(client, request, cancellationToken);
                break;
            case "server.shutdown":
                await HandleServerShutdown(client, request, cancellationToken);
                break;
            case UpgradeMethod:
                await HandleServerUpgrade(client, request, cancellationToken);
                break;
            case ClientSupersedeMethod:
                await HandleClientSupersede(client, request, cancellationToken);
                break;
            case ServerCapabilities.Method:
                if (!request.IsNotification)
                    await client.WriteResponseAsync(request.Id,
                        ServerCapabilities.Build(RegisteredMethods(), RegisteredFeatures(),
                            _desktopHandler.Feed.HasWindow, InstanceId), cancellationToken);
                break;
            case var m when HandlerFor(m) is { } owner:
                // Every handler method is routed by the table it registered into (RouteByMethod), never by a
                // prefix: project.summary sat behind the "project." prefix's handler and turn.report behind no
                // prefix at all, so both answered "method not found" on every daemon while their handler was
                // registered, advertised by server.capabilities and green in its own tests.
                await owner.HandleAsync(m, client, request, cancellationToken);
                break;
            default:
                if (!request.IsNotification)
                {
                    await client.WriteErrorAsync(request.Id, JsonRpcProtocol.MethodNotFound,
                        $"Method '{request.Method}' not found", cancellationToken);
                }
                break;
        }
    }

    /// <summary>
    /// Refuses a request that would start new work while an until-idle plan drains this daemon (<see cref="DrainPolicy"/>,
    /// <see cref="Shutdown.ShutdownPlanner.Draining"/>), unless it carries the user's override for that very plan. True when
    /// it was refused (and answered).
    /// </summary>
    private async Task<bool> RefuseIfDrainingAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return false;
        var work = WorkOf(request.Method);
        if (work is null or RpcWork.Plumbing) return false;
        if (_shutdown?.Draining() is not { } drain) return false;
        if (DrainPolicy.Overrides(request, drain.PlanId))
        {
            ServerLog.Log($"drain {drain.PlanId}: {request.Method} started anyway (the user's override)");
            return false;
        }
        if (!DrainPolicy.IsNewWork(request, work, key => _managerRegistry.TryGetIndexed(key, out _))) return false;
        _shutdown.NoteRefused(drain.PlanId);
        ServerLog.Log($"drain {drain.PlanId}: refused {request.Method} id={request.Id} client={client.Id[..8]} " +
            $"({drain.Working} working, {drain.NeedsInput} needs-input)");
        await client.WriteErrorAsync(request.Id, DrainPolicy.DrainingCode, DrainPolicy.Message(drain.Working, drain.NeedsInput), new
        {
            reason = DrainPolicy.DrainingReason,
            code = DrainPolicy.DrainingReason,
            planId = drain.PlanId,
            action = drain.Action,
            working = drain.Working,
            needsInput = drain.NeedsInput,
            daemonInstanceId = InstanceId,
        }, ct);
        return true;
    }

    internal const string ClientSupersedeMethod = "client.supersede";

    /// <summary>
    /// <c>client.supersede {clientIds, window: true}</c>: a window says that these connections were
    /// ITS OWN, from before its link to this host dropped and came back, and are dead. Each named
    /// connection that is a window of the same origin is faulted here, and the ordinary disconnect
    /// cleanup releases everything it held, at once.
    ///
    /// <para>
    /// Why: a GUI's SSH link dropped and reconnected in seconds, but this host never saw the old
    /// connection end — its relay sat half-open for six minutes — so it stayed the live holder of
    /// every terminal. The window's own new connection was refused as "held by another window", the
    /// user was offered a takeover of terminals nobody else had, and typing did nothing until each
    /// pane was taken over by hand. A window that names its predecessor gains nothing it did not
    /// already have: naming a holder in a takeover is already enough to displace it.
    /// </para>
    /// <para>
    /// Only a window may ask, and only windows of its own origin are faulted: a terminal's or an
    /// agent's connection is never ended this way, and a remote window (the user's phone) cannot end
    /// the desktop's connection, nor the reverse.
    /// </para>
    /// </summary>
    private async Task HandleClientSupersede(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        // "This connection is a terminal's" (HandoverForwarder). Taken from anyone: it only ever allows less.
        if (request.GetParam("process") is { ValueKind: System.Text.Json.JsonValueKind.True })
        {
            client.MarkProcessCaller();
            if (!request.IsNotification) await client.WriteResponseAsync(request.Id, new { superseded = 0 }, ct);
            return;
        }
        if (!client.TryDeclareWindow(request))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Only a window may supersede its earlier connections", ct);
            return;
        }

        var superseded = ClientSupersession.Apply(client, request, _clients);
        if (!request.IsNotification)
            await client.WriteResponseAsync(request.Id, new { superseded }, ct);
    }

    private async Task HandleHealth(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        client.TakeOutputCodec(request);
        await client.OfferTurnsAsync(request);
        if (request.IsNotification)
            return;

        var (status, reason) = ProbeReadiness();
        // Serving, with the terminals it took over, while it still builds the PowerShell sessions they ran under. A
        // field and not a status: every window that predates it reads any status but "ok" as a broken server.
        var starting = !_handoverRebuild.IsCompleted;

        // Capacity, not just liveness: the probe proves a NEW runspace can open, but the
        // degradation mode that motivated these counts is _sessionManagers growing without
        // bound while status stays "ok" — invisible until sm.connect starts failing. The two
        // counts are how a future runaway is read off a number instead of inferred from
        // failing tests.
        var sessionManagers = _sessionManagers.Count;
        var detachedSessionManagers = _sessionManagers.Values.Count(sm => sm.DisconnectedAt is not null);

        // Recovery after a restart depends on the transcript store. Its writes are best effort
        // (a full queue drops them), so a daemon that is "ok" can still be losing history; the
        // count makes that readable instead of discovered after the restart that needed it.
        var persistence = new
        {
            enabled = _transcripts is not null,
            droppedWrites = _transcripts?.DroppedWrites ?? 0L
        };
        var events = new
        {
            subscriptions = _events.SubscriptionCount,
            droppedDeliveries = _events.Dropped,
            log = _eventLog is not null,
            droppedLogWrites = _eventLog?.Dropped ?? 0L,
        };

        var resources = HealthResources.Snapshot(_sessionManagers.Values, _operations,
            _capabilities.FileTree.WatchCount, _capabilities.Db.ClientContainerCount,
            _smHandler.TrackedExecutionCount);
        var memory = HealthResources.Memory();
        var places = _places.Snapshot();

        if (reason is not null)
        {
            await client.WriteResponseAsync(request.Id,
                new { status, reason, starting, pid = Environment.ProcessId, instanceId = InstanceId, predecessorInstanceId = PredecessorInstanceId, predecessorInstanceIds = PredecessorInstanceIds, hostName = ComputerName.Current, clientId = client.Id, shutdown = ShutdownFlag(),
                    sessionManagers, detachedSessionManagers, persistence, events, resources, memory, places },
                cancellationToken);
        }
        else
        {
            await client.WriteResponseAsync(request.Id,
                new { status, starting, pid = Environment.ProcessId, instanceId = InstanceId, predecessorInstanceId = PredecessorInstanceId, predecessorInstanceIds = PredecessorInstanceIds, hostName = ComputerName.Current, clientId = client.Id, shutdown = ShutdownFlag(),
                    sessionManagers, detachedSessionManagers, persistence, events, resources, memory, places },
                cancellationToken);
        }
    }

    /// <summary>
    /// What <c>health</c> says about a pending stop or replace: null when none, else the plan's id, action, reason, state and
    /// deadline (no terminal list: <c>server.shutdownStatus</c> has that). The flag a status line reads.
    /// </summary>
    private object? ShutdownFlag() => _shutdown.Current() is { } plan
        ? new { id = plan.Id, action = plan.Action, reason = plan.Reason, state = plan.State, deadline = plan.Deadline, remainingMs = plan.RemainingMs, whenIdle = plan.WhenIdle, working = plan.Working }
        : null;

    // Process-wide, as the probe it replaces was: readiness is a fact about this process's
    // PowerShell SDK, not about one SessionServer instance.
    private static readonly ReadinessProbe Readiness = ReadinessProbe.CreateDefault();

    /// <summary>
    /// Whether the server can still create new sessions: ("ok", null), or ("degraded", reason)
    /// when the process is alive but cannot serve new sessions. Recent evidence answers first,
    /// and a real probe never blocks the caller — see <see cref="ReadinessProbe"/>.
    /// </summary>
    internal static (string Status, string? Reason) ProbeReadiness() => Readiness.Check();

    private async Task HandleAuth(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var key = request.GetStringParam("key");

        if (key is null || !TerminalSocketAuth.ValidateKey(AuthKey, key))
        {
            if (!request.IsNotification)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.AuthFailed,
                    "Authentication failed", cancellationToken);
            }
            return;
        }

        client.SetAuthenticated();

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new { authenticated = true }, cancellationToken);
        }
    }
}
