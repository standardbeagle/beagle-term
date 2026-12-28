using System.Text.Json;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

internal sealed class WorkspaceMessageHandler : IMessageHandler, IDisposable
{
    /// <summary>
    /// Overall timeout for workspace connection attempts including SSH connect,
    /// bootstrap, and bridge creation. Prevents indefinite hangs on unreachable hosts.
    /// </summary>
    /// <summary>
    /// How long a connect may produce NOTHING before it is abandoned — not how long it may take.
    ///
    /// A fixed total budget is the wrong instrument for this product. Connecting can legitimately
    /// run long: a cold WSL distro, a first-time deploy that uploads a self-contained server over
    /// a slow link, a VPN that has just come up. Killing that at 30 seconds fails work that was
    /// succeeding, and the user is the only one who knows whether it is worth continuing to wait.
    /// So the deadline is on SILENCE, and the answer to "this is taking too long" is the Cancel
    /// button, not a timer. Every progress report is proof of life and restarts the clock; a
    /// connect that is genuinely wedged still fails on its own.
    ///
    /// This mirrors the rule the RPC layer already follows (RequestProgress / GuiRequestProgress
    /// heartbeat every in-flight request, and the receiver restarts its deadline on each tick).
    ///
    /// <para>Sized ABOVE the longest single stage that reports only at its start. It was 30s,
    /// under WSL's cold-boot warm-up and daemon-start stages (60s each, see
    /// <see cref="WslConnection.ColdBootTimeoutMs"/>), so a cold distro that was succeeding was
    /// cancelled here at 30s of a stage that had its own, longer deadline. The stage deadlines
    /// already bound a genuinely wedged step; this is only the backstop behind them.</para>
    ///
    /// <para>Time a PERSON spends answering (password prompt, replace-server confirmation) is
    /// not silence and is not counted — see <see cref="RunConnectWithSilenceDeadlineAsync"/>.</para>
    /// </summary>
    internal static readonly TimeSpan ConnectionSilenceTimeout = TimeSpan.FromMilliseconds(
        Math.Max(WslConnection.ColdBootTimeoutMs, WslConnection.DaemonStartTimeoutMs) + 30_000);

    /// <summary>How often the silence deadline asks the manager whether a person is being asked.</summary>
    private static readonly TimeSpan UserWaitPollInterval = TimeSpan.FromSeconds(1);

    private readonly MessageSender _sender;
    private readonly PtySessionManager _ptySessionManager;
    private readonly SessionContextManager _sessionContextManager;
    private readonly ITransportResolver _transportResolver;
    private readonly IPtyCreatedAnnouncer? _ptyCreated;
    private readonly SessionTransportRegistry _registry;
    private readonly BackgroundDoctorGate _doctorGate = new();

    // WorkspaceConnectionManager.Default is a static singleton that outlives this handler: a GUI
    // reconnect builds a new MessageRouter and a new handler, so subscriptions must be reversible
    // or they accumulate and every event fans out N-fold. See .claude/rules/event-subscriptions.md.
    private readonly EventSubscriptionTracker _tracker = new(msg => DiagnosticLog.Log(msg));
    private int _disposed;

    public WorkspaceMessageHandler(
        MessageSender sender,
        PtySessionManager ptySessionManager,
        SessionContextManager sessionContextManager,
        ITransportResolver transportResolver,
        IPtyCreatedAnnouncer? ptyCreated = null,
        SessionTransportRegistry? registry = null)
    {
        _registry = registry ?? new SessionTransportRegistry();
        _sender = sender;
        _ptySessionManager = ptySessionManager;
        _sessionContextManager = sessionContextManager;
        _transportResolver = transportResolver;
        _ptyCreated = ptyCreated;
    }

    /// <summary>
    /// Sends a failure on the type the caller listens for (<c>workspace:error</c> /
    /// <c>workspace:doctor:error</c>), naming the host and echoing every id the request carried.
    ///
    /// <para>
    /// These are broadcasts matched on <c>host</c>, and several tabs can be connecting to one
    /// host at once — the frontend then cannot tell whose connect failed and, rightly, acts on
    /// none of them. The request's own ids are what make the failure attributable; they used to
    /// be dropped on every path but openTab's <c>processId</c>. Absent when the request carried
    /// none, never null (.claude/rules/correlation-ids.md).
    /// </para>
    /// </summary>
    private void SendError(string type, RequestIds ids, string? host, string error)
    {
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["host"] = host,
            ["error"] = error,
        };
        ids.MergeInto(fields);
        _sender.Send(type, fields);
    }

    /// <summary>
    /// Parse a host URI via the transport resolver, sending workspace:error on failure.
    /// </summary>
    private bool TryParseTransport(string? host, RequestIds ids, out TransportConfig? config)
    {
        if (_transportResolver.TryParse(host, out config))
            return true;

        SendError("workspace:error", ids, host, $"Invalid host URI: {host}");
        return false;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("workspace:connect", HandleWorkspaceConnectAsync);
        register("workspace:attach", HandleWorkspaceAttachAsync);
        register("workspace:openTab", HandleWorkspaceOpenTabAsync);
        register("workspace:doctor", HandleWorkspaceDoctorAsync);
        register("workspace:doctor:fix", HandleWorkspaceDoctorFixAsync);
        register("connections:list", HandleConnectionsListAsync);
        register("connections:resolve", HandleConnectionsResolveAsync);

        // Named methods (not lambdas) so the tracker's `-=` can actually remove them: an anonymous
        // lambda keeps no reference and is unremovable even manually.
        var manager = WorkspaceConnectionManager.Default;
        _tracker.Track(
            () => manager.Reconnected += OnManagerReconnected,
            () => manager.Reconnected -= OnManagerReconnected);
        _tracker.Track(
            () => manager.BootstrapFailed += OnManagerBootstrapFailed,
            () => manager.BootstrapFailed -= OnManagerBootstrapFailed);
    }

    private void OnManagerReconnected(object? sender, WorkspaceReconnectedEventArgs e)
    {
        // The daemon the sessions were recorded under, read NOW, while the reconnect is being
        // announced: EventBridge's handler for the same reconnect asks the new daemon who it is
        // and records the answer in this ledger, and a read after that is the successor's id.
        var recordedDaemon = _registry.Daemons.For(e.Key);
        _ = Task.Run(async () =>
        {
            try
            {
                await ReconcileSessionsAsync(e.Key, e.NewConnection, recordedDaemon);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Log($"[WorkspaceMessageHandler] Session reconciliation failed for {e.Key}: {ex.Message}");
            }
        });
    }

    private void OnManagerBootstrapFailed(object? sender, WorkspaceBootstrapFailedEventArgs e)
    {
        // Nothing failed there: the user has not said yet whether the session server may be sent.
        if (e.Exception is ConnectionFailedException { Setup.Kind: HostSetupKind.FirstInstall }) return;
        _ = RunBackgroundDoctorAsync(e.Key, e.Config);
    }

    /// <summary>
    /// Background diagnostics after a failed bootstrap: single-flight per key with a cooldown
    /// (<see cref="BackgroundDoctorGate"/>). Without it every failed bootstrap on the host — the
    /// doctor's own bridge probe was one, until that probe stopped connecting — re-triggered it,
    /// and one host ran it ~11 times a second.
    /// </summary>
    internal async Task RunBackgroundDoctorAsync(string key, WorkspaceTransportConfig config)
    {
        if (!_doctorGate.TryBegin(key)) return;
        try
        {
            await HandlerYield.OffReadThread();
            await (DoctorRunner ?? RunDoctorAsync)(key, config);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[WorkspaceMessageHandler] Background doctor failed for {key}: {ex.Message}");
        }
        finally
        {
            _doctorGate.End(key);
        }
    }

    /// <summary>Test seam: replaces the real diagnostics run.</summary>
    internal Func<string, WorkspaceTransportConfig, Task>? DoctorRunner { get; set; }

    /// <summary>
    /// Reverses this handler's singleton subscriptions. Called by MessageRouter.Dispose so a GUI
    /// reconnect does not leave the previous handler wired to the manager.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _tracker.Dispose();
    }

    private async Task RunDoctorAsync(string connectionKey, WorkspaceTransportConfig config)
    {
        DiagnosticLog.Log($"[WorkspaceMessageHandler] Running background diagnostics for {connectionKey}");

        var doctor = new ConnectionDoctor(_transportResolver.GetBridgeManager);
        var results = new List<object>();

        var progress = new SyncProgress<DiagnosticResult>(r =>
            results.Add(new
            {
                stage = r.Stage,
                status = r.Status.ToString().ToLowerInvariant(),
                message = r.Message,
                fix = r.Fix,
                fixAction = r.FixAction,
                command = r.Command,
                terminal = r.Terminal
            }));

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await doctor.DiagnoseAsync(config, progress, cts.Token);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[WorkspaceMessageHandler] Doctor diagnostics threw for {connectionKey}: {ex.Message}");
        }

        _sender.Send("workspace:doctor-result", new { connectionKey, results });
    }

    /// <summary>
    /// Runs <paramref name="connect"/> under a SILENCE deadline on <paramref name="cts"/>: every
    /// progress report re-arms it (the caller does that in its reporter), and while the manager
    /// says a person is being asked (<see cref="ISessionBridgeManager.IsAwaitingUser"/>) the
    /// deadline is SUSPENDED. The manager's own connect budget is suspended for exactly those
    /// waits; this deadline used to keep running, and cancelled workspace:connect at 30s while a
    /// 3-minute password prompt or a 60s replace-server question was still on screen.
    ///
    /// <para>
    /// Suspension is armed BEFORE the first poll and set to <see cref="Timeout.InfiniteTimeSpan"/>,
    /// rather than re-scheduled on each poll. A poll that a loaded run starves past the whole
    /// budget otherwise let the timer fire mid-dialog and cancel the connect the prompt was
    /// waiting on. A late poll can only resume too late, never cancel too early.
    /// </para>
    /// </summary>
    internal static async Task<T> RunConnectWithSilenceDeadlineAsync<T>(
        ISessionBridgeManager manager, TransportConfig transport, CancellationTokenSource cts,
        TimeSpan silence, TimeSpan pollInterval, Func<CancellationToken, Task<T>> connect)
    {
        var awaiting = manager.IsAwaitingUser(transport);
        cts.CancelAfter(awaiting ? Timeout.InfiniteTimeSpan : silence);

        using var stop = new CancellationTokenSource();
        var watcher = Task.Run(async () =>
        {
            var suspended = awaiting;
            try
            {
                while (!stop.IsCancellationRequested && !cts.IsCancellationRequested)
                {
                    await Task.Delay(pollInterval, stop.Token).ConfigureAwait(false);

                    var nowAwaiting = manager.IsAwaitingUser(transport);
                    if (nowAwaiting && !suspended)
                    {
                        suspended = true;
                        cts.CancelAfter(Timeout.InfiniteTimeSpan); // a person is answering: not silence
                    }
                    else if (!nowAwaiting && suspended)
                    {
                        suspended = false;
                        cts.CancelAfter(silence); // answered; the host then goes quiet
                    }
                }
            }
            catch (OperationCanceledException) { /* connect finished */ }
            catch (ObjectDisposedException) { /* raced the caller's dispose */ }
        });

        try
        {
            return await connect(cts.Token).ConfigureAwait(false);
        }
        finally
        {
            stop.Cancel();
            await watcher.ConfigureAwait(false);
        }
    }

    private async Task HandleWorkspaceConnectAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var host = payload.TryGetProperty("host", out var hostElement)
            ? hostElement.GetString()
            : null;

        if (string.IsNullOrEmpty(host))
        {
            SendError("workspace:error", ids, "", "workspace:connect requires a host URI");
            return;
        }

        if (!TryParseTransport(host, ids, out var transport))
            return;

        var manager = _transportResolver.GetBridgeManager(transport);
        if (manager is null)
        {
            SendError("workspace:error", ids, host, $"Host URI must use workspace:// or wsl:// scheme, got: {host}");
            return;
        }

        // Declared outside the try so the catch can ask WHICH token fired.
        using var cts = new CancellationTokenSource(ConnectionSilenceTimeout);
        try
        {
            var progress = new SyncProgress<ConnectionProgress>(p =>
            {
                // Proof of life: restart the silence budget, then report the stage.
                cts.CancelAfter(ConnectionSilenceTimeout);
                _sender.Send("workspace:progress", new { host, stage = p.Stage, message = p.Message });
            });
            UserOpen.Tell(payload, manager, transport!.ConnectionKey);
            if (transport!.ConnectionKey is { } askedKey) manager.AskedFor(askedKey);
            var bridge = await RunConnectWithSilenceDeadlineAsync(
                manager, transport!, cts, ConnectionSilenceTimeout, UserWaitPollInterval,
                token => manager.GetOrCreateBridgeAsync(transport!, token, progress));
            var sessions = await _ptySessionManager.ListRemoteSessionsAsync(bridge);

            _sender.Send("workspace:sessions", new
            {
                host,
                sessions = sessions.Select(s => new
                {
                    sessionId = s.Id,
                    name = s.Name,
                    command = s.Command,
                    cwd = s.Cwd,
                    pid = s.Pid,
                    running = s.Running,
                    attached = s.Attached
                })
            });
        }
        catch (OperationCanceledException)
        {
            // Same rule as workspace:openTab below: only this handler's own budget is a fact
            // it can state. See the longer note there.
            var what = cts.IsCancellationRequested
                ? $"timed out after {ConnectionSilenceTimeout.TotalSeconds}s of silence"
                : "was cancelled or timed out while connecting";
            SendError("workspace:error", ids, host, $"Connection to {host} {what}");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[WorkspaceMessageHandler] HandleWorkspaceConnectAsync failed: {ex}");
            SendError("workspace:error", ids, host, ErrorSanitizer.ForClient(ex));
        }
    }

    private async Task HandleWorkspaceAttachAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var host = payload.TryGetProperty("host", out var hostElement)
            ? hostElement.GetString()
            : null;

        // Both spellings, because the one producer disagrees with this reader: the frontend
        // (`pty.svelte.ts` attachWorkspaceSession) has always sent `sessionId`, so every
        // workspace:attach it issued was answered "requires a remoteSessionId" and attaching to a
        // listed remote session never worked from the UI. `remoteSessionId` is the more honest
        // name here (it names an id in the DAEMON's space, not this GUI's) so it is read first and
        // stays the documented one; `sessionId` is accepted so the existing caller works.
        var remoteSessionId = payload.TryGetProperty("remoteSessionId", out var rsidElement)
            ? rsidElement.GetString()
            : null;

        if (string.IsNullOrWhiteSpace(remoteSessionId)
            && payload.TryGetProperty("sessionId", out var sidElement)
            && sidElement.ValueKind == JsonValueKind.String)
        {
            remoteSessionId = sidElement.GetString();
        }

        if (string.IsNullOrEmpty(host))
        {
            SendError("workspace:error", ids, "", "workspace:attach requires a host URI");
            return;
        }

        if (string.IsNullOrWhiteSpace(remoteSessionId))
        {
            SendError("workspace:error", ids, host, "workspace:attach requires a remoteSessionId (or sessionId)");
            return;
        }

        if (!TryParseTransport(host, ids, out var transport))
            return;

        if (_transportResolver.GetBridgeManager(transport) is null)
        {
            SendError("workspace:error", ids, host, $"Host URI must use workspace:// or wsl:// scheme, got: {host}");
            return;
        }

        var cols = payload.TryGetProperty("cols", out var colsElement)
            ? colsElement.GetInt32()
            : 80;

        var rows = payload.TryGetProperty("rows", out var rowsElement)
            ? rowsElement.GetInt32()
            : 24;

        try
        {
            var session = await _ptySessionManager.AttachRemoteSessionAsync(
                transport!, remoteSessionId, cols, rows);

            // Registered under the GUI's local PTY id; the daemon lists it under the id it was
            // attached from, which is what a reconcile must ask about.
            _sessionContextManager.RegisterBridgeSession(session.Id, transport!, daemonListedId: remoteSessionId);

            void SendCreated() => _sender.Send("pty:created", new
            {
                sessionId = session.Id,
                command = session.Command,
                name = session.Name,
                pid = session.Pid,
                host = session.Host,
                transport = session.TransportKind,
                cols,
                rows,
                cwd = session.Cwd
            });

            if (_ptyCreated is null) SendCreated();
            else if (!_ptyCreated.AnnounceCreated(session.Id, SendCreated))
                SendError("workspace:error", ids, host, "The program in this terminal has ended.");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[WorkspaceMessageHandler] HandleWorkspaceAttachAsync failed: {ex}");
            SendError("workspace:error", ids, host, ErrorSanitizer.ForClient(ex));
        }
    }

    private async Task HandleWorkspaceOpenTabAsync(JsonElement payload)
    {
        DiagnosticLog.Log($"workspace:openTab received, payload: {PayloadLog.Shape(payload)}");

        // Every failure below names the tab that asked: `processId` is what the frontend matches
        // a failed connect on, and it comes back through these ids with the rest of them.
        var ids = RequestIds.From(payload);

        var host = payload.TryGetProperty("host", out var hostElement)
            ? hostElement.GetString()
            : null;

        var processId = payload.TryGetProperty("processId", out var pidElement)
            ? pidElement.GetString()
            : null;

        // Converge the legacy session id onto the bridge session-manager id. The frontend
        // already holds a per-process sessionManagerId from sm.connect; reusing it as the
        // sessionId means both id spaces resolve the SAME daemon session manager (the
        // daemon shares one _sessionManagers dict across sm.* and ps.* handlers). This
        // unifies the sm:* family (keyed by sessionManagerId) and the legacy ISessionContext
        // family (ps.*, keyed by sessionId) so neither can route to the wrong/empty session.
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smElement)
            ? smElement.GetString()
            : null;

        if (string.IsNullOrEmpty(host))
        {
            DiagnosticLog.Log("workspace:openTab: host is empty");
            SendError("workspace:error", ids, "", "workspace:openTab requires a host URI");
            return;
        }

        if (!TryParseTransport(host, ids, out var transport))
            return;

        // The daemon that serves the tab: a psremote:// runspace is the LOCAL daemon's.
        var manager = _transportResolver.GetServingManager(transport);
        if (manager is null)
        {
            SendError("workspace:error", ids, host, $"Host URI must use workspace:// or wsl:// (or psremote://) scheme, got: {host}");
            return;
        }

        // Declared outside the try so the catch can ask WHICH token fired.
        using var cts = new CancellationTokenSource(ConnectionSilenceTimeout);
        try
        {
            var progress = new SyncProgress<ConnectionProgress>(p =>
            {
                // Proof of life: restart the silence budget, then report the stage.
                cts.CancelAfter(ConnectionSilenceTimeout);
                _sender.Send("workspace:progress", new { host, stage = p.Stage, message = p.Message });
            });
            DiagnosticLog.Log($"Creating bridge for transport: {transport!.GetType().Name}");
            if (transport!.ConnectionKey is { } askedKey) manager.AskedFor(askedKey);
            var bridge = await RunConnectWithSilenceDeadlineAsync(
                manager, transport!, cts, ConnectionSilenceTimeout, UserWaitPollInterval,
                token => manager.GetOrCreateBridgeAsync(transport!, token, progress));
            DiagnosticLog.Log("Bridge created successfully");

            // Verify the connection is actually usable by sending a round-trip request
            // through the bridge before handing the session to the user.
            progress?.Report(new ConnectionProgress("bridge:verify", "Verifying connection..."));
            var pingResponse = await bridge.SendRequestAsync("session.list", ct: cts.Token);
            if (pingResponse.IsError)
                throw new InvalidOperationException(
                    $"Bridge verification failed: {pingResponse.Error!.Message}");
            DiagnosticLog.Log("Bridge verification passed");
        }
        catch (OperationCanceledException)
        {
            // Say only what this handler can actually determine. It owns ONE token — its own
            // budget — and never sees the caller's, so a bare OperationCanceledException here
            // is either that budget expiring, an inner stage deadline (SSH connect, ~15s), or
            // the user pressing cancel. Naming any one of those unconditionally is wrong for
            // the other two: this used to report every cancellation as "timed out after 30s",
            // which told a user who had just cancelled that their connection had waited 30s,
            // and told a 15s stage timeout the same. The precise cause travels on
            // connection:stateChanged (failureReason), which is the authoritative channel.
            var timedOut = cts.IsCancellationRequested;
            var what = timedOut
                ? $"timed out after {ConnectionSilenceTimeout.TotalSeconds}s of silence"
                : "was cancelled or timed out while connecting";
            DiagnosticLog.Log($"Bridge creation {(timedOut ? "TIMED OUT" : "ENDED EARLY")} for {host}");
            SendError("workspace:error", ids, host, $"Connection to {host} {what}");
            return;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"Bridge creation FAILED: {ex}");
            SendError("workspace:error", ids, host, $"Connection failed: {ErrorSanitizer.ForClient(ex)}");
            return;
        }

        var sessionId = !string.IsNullOrEmpty(sessionManagerId)
            ? sessionManagerId
            : Guid.NewGuid().ToString("N");
        _sessionContextManager.RegisterBridgeSession(sessionId, transport!);

        var name = transport switch
        {
            WslTransportConfig wsl => $"WSL{(wsl.Distro != null ? $": {wsl.Distro}" : "")}",
            WorkspaceTransportConfig ws => $"WS: {ws.Username ?? ""}@{ws.Hostname}",
            PsRemoteTransportConfig ps => $"PS: {ps.HostLabel}",
            _ => host
        };

        DiagnosticLog.Log($"Sending session:created sessionId={sessionId} name={name} host={host} processId={processId}");
        // Echoes every id the request carried (correlation id included): the reply is a broadcast,
        // and a second window restoring the same layout sends openTab for the same process ids —
        // the correlation id is the only thing that says which window asked.
        _sender.ReplyAs("session:created", ids, new Dictionary<string, object?>
        {
            ["sessionId"] = sessionId, ["name"] = name, ["host"] = host, ["processId"] = processId,
        });
    }

    private async Task HandleWorkspaceDoctorAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var host = payload.TryGetProperty("host", out var hostElement)
            ? hostElement.GetString()
            : null;

        if (string.IsNullOrEmpty(host))
        {
            SendError("workspace:doctor:error", ids, "", "workspace:doctor requires a host URI");
            return;
        }

        if (!TryParseTransport(host, ids, out var transport))
            return;

        var doctor = new ConnectionDoctor(_transportResolver.GetBridgeManager);
        var progress = new SyncProgress<DiagnosticResult>(r =>
            _sender.Send("workspace:doctor:check", new
            {
                host,
                stage = r.Stage,
                status = r.Status.ToString().ToLowerInvariant(),
                message = r.Message,
                fix = r.Fix,
                fixAction = r.FixAction,
                command = r.Command,
                terminal = r.Terminal
            }));

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var results = await doctor.DiagnoseAsync(transport!, progress, cts.Token);

            _sender.Send("workspace:doctor:done", new
            {
                host,
                results = results.Select(r => new
                {
                    stage = r.Stage,
                    status = r.Status.ToString().ToLowerInvariant(),
                    message = r.Message,
                    fix = r.Fix,
                    fixAction = r.FixAction,
                    command = r.Command,
                    terminal = r.Terminal
                })
            });
        }
        catch (OperationCanceledException)
        {
            SendError("workspace:doctor:error", ids, host, "Diagnostics timed out");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[WorkspaceMessageHandler] HandleWorkspaceDoctorAsync failed: {ex}");
            SendError("workspace:doctor:error", ids, host, ErrorSanitizer.ForClient(ex));
        }
    }

    private async Task HandleWorkspaceDoctorFixAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var host = payload.TryGetProperty("host", out var hostElement)
            ? hostElement.GetString()
            : null;

        var fixAction = payload.TryGetProperty("fixAction", out var fixElement)
            ? fixElement.GetString()
            : null;

        if (string.IsNullOrEmpty(host))
        {
            SendError("workspace:doctor:error", ids, "", "workspace:doctor:fix requires a host URI");
            return;
        }

        if (string.IsNullOrEmpty(fixAction))
        {
            SendError("workspace:doctor:error", ids, host, "workspace:doctor:fix requires a fixAction");
            return;
        }

        if (!TryParseTransport(host, ids, out var transport))
            return;

        var doctor = new ConnectionDoctor(_transportResolver.GetBridgeManager);

        try
        {
            // Adding a login key waits on the person for the password (the prompt's own budget).
            using var cts = new CancellationTokenSource(fixAction.StartsWith(ConnectionDoctor.InstallLoginKeyAction, StringComparison.Ordinal)
                ? TimeSpan.FromMilliseconds(CredentialPrompter.DefaultPromptTimeoutMs) + TimeSpan.FromSeconds(60)
                : TimeSpan.FromSeconds(60));
            var result = await doctor.FixAsync(transport!, fixAction, cts.Token);

            _sender.Send("workspace:doctor:fix:result", new
            {
                host,
                fixAction,
                status = result.Status.ToString().ToLowerInvariant(),
                message = result.Message
            });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[WorkspaceMessageHandler] HandleWorkspaceDoctorFixAsync failed: {ex}");
            SendError("workspace:doctor:error", ids, host, $"Fix failed: {ErrorSanitizer.ForClient(ex)}");
        }
    }

    /// <summary>Whether this computer can have WSL at all (Windows); tests turn it on to drive a fake one.</summary>
    internal static Func<bool> ListsWsl { get; set; } = OperatingSystem.IsWindows;

    /// <summary>How long the connection list waits for WSL before answering without it.</summary>
    internal static TimeSpan ConnectionsListWslWait { get; set; } = TimeSpan.FromSeconds(2);

    private async Task HandleConnectionsListAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        // Off the transport's read thread: the SSH config parse below is synchronous file work.
        await Task.Yield();
        var connections = new List<object>
        {
            new { kind = "local", name = "Local PowerShell" }
        };

        // WSL is asked through WslHealth (bounded, shared, cached) and BESIDE the SSH listing, never in front of it:
        // with the WSL service hung this request used to wait out wsl.exe before it answered at all, so the picker
        // showed no SSH host either — a broken WSL looked like broken SSH. The reply waits a short while for WSL
        // and otherwise goes without it, saying so (`wslPending`); the probe goes on, and the picker's next ask is
        // answered from its result.
        // Fresh: the picker shows the user WSL's state, and a working answer from up to 30s ago listed a WSL that had
        // hung since as available (WslHealth.FreshFor).
        var wslTask = ListsWsl() ? BeagleTerm.Utilities.WslHealth.GetFreshAsync() : null;

        // List SSH hosts from ~/.ssh/config
        try
        {
            var seenUris = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (alias, hostConfig) in TransportConfig.ListSshHosts())
            {
                var user = hostConfig.User ?? Environment.UserName;
                var host = hostConfig.HostName ?? alias;
                var portSuffix = hostConfig.Port.HasValue && hostConfig.Port.Value != 22
                    ? $":{hostConfig.Port.Value}" : "";
                var uri = $"workspace://{user}@{host}{portSuffix}";
                if (!seenUris.Add(uri))
                    continue;
                connections.Add(new { kind = "workspace", name = alias, uri });
            }
        }
        catch { /* SSH config unavailable */ }

        // Hosts reached before with ssh, for someone with no ~/.ssh/config: a suggestion each,
        // resolved the way the Host box resolves it, after every Host block (which wins).
        try
        {
            var sshHosts = TransportConfig.ListSshHosts();
            var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (alias, cfg) in sshHosts)
            {
                listed.Add(alias);
                if (cfg.HostName is { } hn) listed.Add(hn);
            }
            foreach (var (host, port) in KnownHostsReader.ListHosts(KnownHostsReader.DefaultPath()))
            {
                if (listed.Contains(host)) continue;
                var typed = port is null ? host : host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";
                var resolved = HostInputResolver.Resolve(typed, sshHosts, Environment.UserName);
                if (resolved.Error is not null || resolved.Uri is null) continue;
                connections.Add(new { kind = "workspace", name = typed, uri = resolved.Uri, source = "known_hosts" });
            }
        }
        catch (Exception ex) { DiagnosticLog.Log($"[WorkspaceMessageHandler] known_hosts listing skipped: {ex.Message}"); }

        var reply = new Dictionary<string, object?>();
        // Who a host typed with no user@ connects as: shown in the Host box, as ssh would use it.
        reply["localUser"] = Environment.UserName;
        if (wslTask is not null)
        {
            BeagleTerm.Utilities.WslHealthReport? wsl = null;
            try { wsl = await wslTask.WaitAsync(ConnectionsListWslWait).ConfigureAwait(false); }
            catch (TimeoutException) { reply["wslPending"] = true; }
            if (wsl is not null)
            {
                // After local, before SSH: the order the picker has always shown.
                connections.InsertRange(1, wsl.Distros.Select(d => (object)new { kind = "wsl", name = d, uri = $"wsl://{d}" }));
                reply["wsl"] = new { state = wsl.Wire, message = wsl.UserMessage };
            }
        }
        reply["connections"] = connections;

        // Echo the request's ids: the picker matches its answer on them, so an id-less broadcast
        // could hand one picker's reply to another (and rpc.ts never matches an id-less reply).
        _sender.Reply("connections:list", ids, reply);
    }

    /// <summary>
    /// What a line typed into the "Connect to a host" box means (<see cref="HostInputResolver"/>):
    /// answered as the person types, so the box can show "beagle@10.0.0.7:22, through Host build4"
    /// before anything connects. Reads ~/.ssh/config; contacts nothing.
    /// </summary>
    private async Task HandleConnectionsResolveAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        await Task.Yield();
        var input = payload.TryGetProperty("input", out var inputEl) && inputEl.ValueKind == JsonValueKind.String
            ? inputEl.GetString()
            : null;
        if (input is { Length: > 1024 }) input = input[..1024];

        IReadOnlyList<(string Alias, SshHostConfig Config)> sshHosts;
        try { sshHosts = TransportConfig.ListSshHosts(); }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[WorkspaceMessageHandler] connections:resolve could not read the SSH config: {ex.Message}");
            sshHosts = [];
        }

        var r = HostInputResolver.Resolve(input, sshHosts, Environment.UserName);
        _sender.Reply("connections:resolve", ids, new Dictionary<string, object?>
        {
            ["input"] = input,
            ["error"] = r.Error,
            ["kind"] = r.Kind,
            ["uri"] = r.Uri,
            ["host"] = r.Host,
            ["user"] = r.User,
            ["userIsDefault"] = r.UserIsDefault,
            ["port"] = r.Port,
            ["portIsDefault"] = r.PortIsDefault,
            ["alias"] = r.Alias,
            ["match"] = r.Match,
            ["suggestedName"] = r.SuggestedName,
        });
    }

    /// <summary>
    /// After a workspace reconnect, queries the remote daemon for its live sessions
    /// and reconciles against our known remote sessions. Sends a session:reconciled
    /// message to the frontend with alive/lost session lists.
    /// </summary>
    internal Task ReconcileSessionsAsync(string connectionKey, ISessionBridge connection)
        => ReconcileSessionsAsync(connectionKey, connection, _registry.Daemons.For(connectionKey));

    /// <param name="recordedDaemon">
    /// The daemon the sessions were last seen under, captured when the reconnect was announced and
    /// never read after the list is asked for: the reconnect's other handlers record the NEW daemon
    /// while the list is in flight, and a "before" read then is the "after". A live upgrade's
    /// successor then looked like the daemon that owned the sessions, and a manager it was still
    /// rebuilding, unlisted for that moment, was reported as a proven exit ("Session lost").
    /// </param>
    internal async Task ReconcileSessionsAsync(string connectionKey, ISessionBridge connection,
        string? recordedDaemon)
    {
        var knownSessions = _sessionContextManager.GetSessionsByConnectionKey(connectionKey);
        if (knownSessions.Count == 0)
        {
            DiagnosticLog.Log($"[WorkspaceMessageHandler] No known sessions for {connectionKey}, skipping reconciliation");
            return;
        }

        JsonRpcResponse? response = null;
        string? failure = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            response = await connection.SendRequestAsync("session.list", null, cts.Token);
        }
        catch (Exception ex)
        {
            failure = ex.Message;
        }

        // Each registration is asked about under the id the DAEMON lists it by. Those are not the
        // registration ids for an attached PTY: it is registered under the GUI's local PTY id,
        // which no session.list can name, so asking about that id reported a PTY the daemon was
        // listing running as unverified — or, against the same daemon, as LOST. The verdict is
        // reported back under the registration id, the one the frontend knows the session by.
        string ListedId(BridgeSessionContext s) => string.IsNullOrEmpty(s.DaemonListedId) ? s.Id : s.DaemonListedId;
        var ids = knownSessions.Select(ListedId).Distinct(StringComparer.Ordinal).ToList();
        var reconcile = SessionReconciler.FromSessionList(response, ids, recordedDaemon, failure);
        _registry.Daemons.Note(connectionKey, reconcile.DaemonInstanceId);

        if (failure is not null || response is null || response.IsError)
        {
            DiagnosticLog.Log($"[WorkspaceMessageHandler] session.list failed for {connectionKey}: " +
                $"{failure ?? response?.Error?.Message ?? "no reply"} — nothing reconciled");
            return;
        }

        var alive = new List<object>();
        var lost = new List<string>();
        var exited = new List<object>();
        var restarted = new List<string>();
        var unverified = new List<string>();
        var exitedPtySessions = new List<(string SessionId, int? ExitCode)>();

        foreach (var session in knownSessions)
        {
            var listedId = ListedId(session);
            reconcile.Listed.TryGetValue(listedId, out var remoteInfo);
            switch (reconcile.Verdicts[listedId])
            {
                case ReconcileVerdict.Alive:
                    alive.Add(new { sessionId = session.Id, host = session.Host, type = remoteInfo?.Type ?? "pty" });
                    break;
                case ReconcileVerdict.Exited e when remoteInfo is not null:
                    exited.Add(new { sessionId = session.Id, exitCode = e.ExitCode, type = remoteInfo.Type });
                    if (remoteInfo.Type == "pty")
                        exitedPtySessions.Add((session.Id, e.ExitCode));
                    break;
                case ReconcileVerdict.Exited:
                    // Not listed by the very daemon that owned it: gone, code unknown.
                    lost.Add(session.Id);
                    break;
                case ReconcileVerdict.DaemonRestarted:
                    // A casualty, not an exit: the reconnect's rebind brings the session manager
                    // back on the new daemon and restore reports what could not come back.
                    restarted.Add(session.Id);
                    break;
                case ReconcileVerdict.Unverified:
                    unverified.Add(session.Id);
                    break;
            }
        }

        DiagnosticLog.Log($"[WorkspaceMessageHandler] Session reconciliation for {connectionKey}: " +
            $"{alive.Count} alive, {exited.Count} exited, {lost.Count} lost, {restarted.Count} lost to a daemon restart, " +
            $"{unverified.Count} unverified");

        foreach (var (sessionId, exitCode) in exitedPtySessions)
            _sender.Send("pty:exited", new { sessionId, exitCode });

        _sender.Send("session:reconciled", new
        {
            connectionKey, alive, lost, exited, restarted, unverified,
            daemonInstanceId = reconcile.DaemonInstanceId
        });
    }
}
