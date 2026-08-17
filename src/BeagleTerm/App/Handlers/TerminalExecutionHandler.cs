using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Pty;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Notifications;
using BeagleTerm.Layout;
using BeagleTerm.Store;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Handles core terminal execution messages: execute, cancel, session lifecycle,
/// completions, and children. Owns the per-session execution queue that serializes
/// commands so the message loop never blocks.
/// </summary>
internal sealed class TerminalExecutionHandler : IMessageHandler, IDisposable
{
    private readonly MessageSender _sender;
    private readonly SessionManager _sessionManager;
    private readonly SessionContextManager _sessionContextManager;
    private readonly BackgroundProcessManager _backgroundManager;
    private readonly PtySessionManager _ptySessionManager;
    private readonly NotificationService _notificationService;
    private readonly EnvironmentHandler _environmentHandler;
    private readonly ConcurrentDictionary<string, string> _backgroundedExecutions;
    private readonly SessionStore _sessionStore;
    private readonly LayoutService _layout;
    private readonly Action<ISessionBridge>? _wireLocalBridge;

    // Per-session execution queue
    private readonly ConcurrentDictionary<string, Channel<Func<Task>>> _sessionQueues = new();
    private readonly ConcurrentDictionary<string, Task> _sessionDrainTasks = new();
    // Cancel in-flight completion requests per session
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _completionCtsMap = new();
    // Serialize runspace access per session (completions vs execute)
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sessionRunspaceLocks = new();

    public TerminalExecutionHandler(
        MessageSender sender,
        SessionManager sessionManager,
        SessionContextManager sessionContextManager,
        BackgroundProcessManager backgroundManager,
        PtySessionManager ptySessionManager,
        NotificationService notificationService,
        EnvironmentHandler environmentHandler,
        ConcurrentDictionary<string, string> backgroundedExecutions,
        SessionStore sessionStore,
        LayoutService layout,
        Action<ISessionBridge>? wireLocalBridge = null)
    {
        _sender = sender;
        _sessionManager = sessionManager;
        _sessionContextManager = sessionContextManager;
        _backgroundManager = backgroundManager;
        _ptySessionManager = ptySessionManager;
        _notificationService = notificationService;
        _environmentHandler = environmentHandler;
        _backgroundedExecutions = backgroundedExecutions;
        _sessionStore = sessionStore;
        _layout = layout;
        _wireLocalBridge = wireLocalBridge;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("execute", p => { HandleExecuteEnqueue(p); return Task.CompletedTask; });
        register("cancel", p => { HandleCancel(p); return Task.CompletedTask; });
        register("createSession", HandleCreateSessionAsync);
        register("closeSession", p => { HandleCloseSession(p); return Task.CompletedTask; });
        register("closeAllSessions", _ => { HandleCloseAllSessions(); return Task.CompletedTask; });
        register("getCompletions", p => { HandleGetCompletionsAsync(p); return Task.CompletedTask; });
        register("getChildren", p => { HandleGetChildren(p); return Task.CompletedTask; });
        register("bashMode:status", p => { HandleBashModeStatus(p); return Task.CompletedTask; });
    }

    private void HandleExecuteEnqueue(JsonElement payload)
    {
        var command = payload.GetProperty("command").GetString()!;
        var sessionId = payload.TryGetProperty("sessionId", out var sidElement)
            ? sidElement.GetString()
            : null;
        // Default to true (transpilation on) when bashMode is not present in the
        // payload, preserving backwards compatibility with callers that predate the toggle.
        var bashMode = !payload.TryGetProperty("bashMode", out var bashEl)
            || bashEl.ValueKind != JsonValueKind.False;

        var trimmedCommand = command.Trim().ToLowerInvariant();
        if (trimmedCommand is "clear" or "cls" or "clear-host")
        {
            var clearCtx = _sessionContextManager.GetContext(sessionId ?? "default");
            clearCtx.ClearScreen();
            _sender.Send("terminal:clear", new { sessionId = clearCtx.Id });
            return;
        }

        var context = _sessionContextManager.GetContext(sessionId ?? "default");

        // When bash mode is active, attempt transpilation before execution.
        // TranspileBash returns null if the input isn't valid bash, so the
        // original command is used as-is in that case.
        var effectiveCommand = bashMode
            ? context.TranspileBash(command) ?? command
            : command;
        CancelCompletionsForSession(context.Id);
        EnqueueSessionWork(context.Id, () => ExecuteOnContext(context, effectiveCommand));
    }

    private async Task ExecuteOnContext(ISessionContext context, string command)
    {
        var executionId = Guid.NewGuid().ToString();
        var sessionId = context.Id;
        DiagnosticLog.Log($"terminal:started executionId={executionId} sessionId={sessionId} command={command}");
        _sender.Send("terminal:started", new { executionId, command, sessionId });

        string? GetBackgroundProcessId()
        {
            return _backgroundedExecutions.TryGetValue(executionId, out var bgId) ? bgId : null;
        }

        // --- Object batching: collect objects and flush periodically ---
        var objectBatch = new List<ObjectData>();
        var batchLock = new object();
        Timer? batchTimer = null;

        void FlushObjectBatch()
        {
            List<ObjectData>? toSend = null;
            lock (batchLock)
            {
                if (objectBatch.Count > 0)
                {
                    toSend = new List<ObjectData>(objectBatch);
                    objectBatch.Clear();
                }
            }
            if (toSend != null)
            {
                _sender.Send("terminal:objects", new { executionId, objects = toSend });
            }
        }

        // Flush every 16ms (~60fps) for smooth progressive rendering
        batchTimer = new Timer(_ => FlushObjectBatch(), null, 16, 16);

        void HandleOutput(OutputBlock output)
        {
            // Flush any pending objects before text so ordering is preserved
            FlushObjectBatch();
            var bgId = GetBackgroundProcessId();
            if (bgId != null)
            {
                _backgroundManager.AddOutput(bgId, new TextOutput(output));
            }
            else
            {
                _sender.Send("terminal:output", new { executionId, output });
            }
        }

        void HandleObject(ObjectData obj)
        {
            var bgId = GetBackgroundProcessId();
            if (bgId != null)
            {
                _backgroundManager.AddOutput(bgId, new ObjectOutput(obj));
            }
            else
            {
                lock (batchLock)
                {
                    objectBatch.Add(obj);
                }
            }
        }

        void HandleError(string error)
        {
            // Flush any pending objects before error so ordering is preserved
            FlushObjectBatch();
            var bgId = GetBackgroundProcessId();
            if (bgId != null)
            {
                _backgroundManager.AddOutput(bgId, new ErrorOutput(error));
            }
            else
            {
                _sender.Send("terminal:error", new { executionId, error });
            }
        }

        try
        {
            // Real exit code from the runspace: a native command that fails nonzero without
            // throwing (e.g. `git push`) must be reported as a failure, not a hardcoded 0.
            var exitCode = await context.ExecuteAsync(command, HandleOutput, HandleObject, HandleError);

            // Flush remaining objects before sending complete
            batchTimer?.Dispose();
            FlushObjectBatch();

            var bgId = GetBackgroundProcessId();
            if (bgId != null)
            {
                _backgroundManager.Complete(bgId, exitCode);
            }
            else
            {
                _sender.Send("terminal:complete", new { executionId, exitCode });
            }
        }
        catch (OperationCanceledException)
        {
            batchTimer?.Dispose();
            FlushObjectBatch();

            var bgId = GetBackgroundProcessId();
            if (bgId != null)
            {
                _backgroundManager.Complete(bgId, -1, cancelled: true);
            }
            else
            {
                _sender.Send("terminal:complete", new { executionId, exitCode = -1, cancelled = true });
            }
        }
        catch (Exception ex)
        {
            batchTimer?.Dispose();
            FlushObjectBatch();

            var bgId = GetBackgroundProcessId();
            if (bgId != null)
            {
                _backgroundManager.AddOutput(bgId, new ErrorOutput(ex.Message));
                _backgroundManager.Complete(bgId, 1);
            }
            else
            {
                _sender.Send("terminal:error", new { executionId, error = ex.Message });
                _sender.Send("terminal:complete", new { executionId, exitCode = 1 });
            }
        }
        finally
        {
            _backgroundedExecutions.TryRemove(executionId, out _);
        }

        _environmentHandler.SendEnvironment(sessionId);
    }

    private void HandleCancel(JsonElement payload)
    {
        var sessionId = payload.TryGetProperty("sessionId", out var sidElement)
            ? sidElement.GetString()
            : null;

        var context = _sessionContextManager.GetContext(sessionId ?? "default");
        context.Cancel();
        _sender.Send("terminal:cancelled", new { sessionId = context.Id });
    }

    private async Task HandleCreateSessionAsync(JsonElement payload)
    {
        var name = payload.TryGetProperty("name", out var nameElement)
            ? nameElement.GetString()
            : null;

        var processId = payload.TryGetProperty("processId", out var pidElement)
            ? pidElement.GetString()
            : null;

        // The id the GUI knows this session by. Registered as an alias below so anything that
        // names the session manager — every SessionScope, among others — resolves to this
        // session's context. Remote sessions already converge the two ids; local did not, which
        // is why a scope naming a local session used to resolve to nothing.
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smElement)
            ? smElement.GetString()
            : null;

        // Wait for the local bridge to finish initializing (races with startup).
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        bool available;
        try
        {
            available = await _sessionContextManager.TryInitializeLocalBridgeAsync(cts.Token);
        }
        catch (Exception ex)
        {
            _sender.Send("session:error", new { processId, error = $"Local session server failed to start: {ex.Message}" });
            return;
        }

        if (!available)
        {
            _sender.Send("session:error", new { processId, error = "Local session server binary not found. Run: dotnet build src/BeagleTerm.SessionServer" });
            return;
        }

        if (_sessionContextManager.CurrentLocalBridge is { } bridge)
            _wireLocalBridge?.Invoke(bridge);

        // Create an in-process Session as companion (used by control socket, plugins,
        // and background execution until those are migrated to the bridge).
        var session = _sessionManager.CreateSession(name);

        // All local sessions are routed through the local SessionServer bridge.
        _sessionContextManager.RegisterLocalBridgeSession(session.Id, sessionManagerId);

        _sender.Send("session:created", new { sessionId = session.Id, name = session.Name, processId });
    }

    private void HandleCloseSession(JsonElement payload)
    {
        var sessionId = payload.GetProperty("sessionId").GetString()!;

        _sessionContextManager.UnregisterSession(sessionId);

        // Local bridge sessions also have an in-process Session to close
        if (_sessionManager.GetSession(sessionId) is not null)
            _sessionManager.CloseSession(sessionId);

        _sender.Send("session:closed", new { sessionId });
    }

    private void HandleCloseAllSessions()
    {
        _sessionContextManager.UnregisterAll();
        _sessionManager.DisposeAll();
        _ptySessionManager.CloseAllSessions();

        // Clear jobs so stale jobs don't re-appear via listJobs on the next page load.
        // Without this, background tests that ran Start-Job leave jobs in the manager,
        // which causes sidebar auto-open in subsequent tests.
        _sessionManager.JobManager.ClearAllJobs();

        // Clear background processes so completed/running processes from prior
        // test runs don't pollute the background:list response and auto-open
        // the sidebar in subsequent tests.
        _backgroundManager.ClearAll();

        // Clear buffered notifications so the notification:list response
        // doesn't return stale notifications from prior test runs, which
        // would show the notification badge and auto-open the sidebar.
        _notificationService.ClearRecentNotifications();

        // Clear desktop layout (memory + store) so the next page load starts
        // fresh with a single default desktop. LayoutService is the authoritative
        // in-memory owner, so clearing only the store would leave stale desktops
        // in memory that restore would still return.
        _layout.Clear();

        // Complete session queue channel writers so in-flight drain tasks don't execute
        // against disposed sessions (which would produce runspace-closed errors).
        foreach (var channel in _sessionQueues.Values)
            channel.Writer.TryComplete();
        _sessionQueues.Clear();
        _sessionDrainTasks.Clear();
        _backgroundedExecutions.Clear();

        // Force GC to reclaim native PowerShell runspace resources immediately.
        // Without this, rapid create/dispose cycles (E2E tests calling closeAllSessions
        // before each test) exhaust native handles after ~70 iterations because the
        // finalizer thread can't keep up with the allocation rate.
        GC.Collect();
        GC.WaitForPendingFinalizers();

        _sender.Send("sessions:allClosed", new { });
    }

    private void HandleBashModeStatus(JsonElement payload)
    {
        var sessionId = payload.TryGetProperty("sessionId", out var sidEl)
            ? sidEl.GetString()
            : null;

        var session = sessionId != null
            ? _sessionManager.GetSession(sessionId)
            : _sessionManager.GetOrCreateDefaultSession();

        if (session == null)
        {
            _sender.Send("bashMode:status", new { loaded = false, error = "No session available" });
            return;
        }

        _sender.Send("bashMode:status", new
        {
            loaded = session.PsBashModuleLoaded,
            error = session.PsBashLoadError,
            sessionId = session.Id
        });
    }

    private void HandleGetCompletionsAsync(JsonElement payload)
    {
        var input = payload.GetProperty("input").GetString() ?? "";
        var cursorPosition = payload.GetProperty("cursorPosition").GetInt32();
        var requestId = payload.TryGetProperty("requestId", out var reqIdElement)
            ? reqIdElement.GetString() ?? Guid.NewGuid().ToString()
            : Guid.NewGuid().ToString();
        var sessionId = payload.TryGetProperty("sessionId", out var sidElement)
            ? sidElement.GetString()
            : null;

        // All sessions (local and remote) go through the context manager.
        _ = Task.Run(() =>
        {
            try
            {
                var context = _sessionContextManager.GetContext(sessionId ?? "default");
                var result = context.GetCompletions(input, cursorPosition);
                _sender.Send("completions:result", new { requestId, result });
            }
            catch
            {
                _sender.Send("completions:result", new { requestId, result = (object?)null });
            }
        });
    }

    private void HandleGetChildren(JsonElement payload)
    {
        var path = payload.GetProperty("path").GetString()!;
        var requestId = payload.TryGetProperty("requestId", out var reqIdElement)
            ? reqIdElement.GetString() ?? Guid.NewGuid().ToString()
            : Guid.NewGuid().ToString();
        var sessionId = payload.TryGetProperty("sessionId", out var sidElement)
            ? sidElement.GetString()
            : null;

        var context = _sessionContextManager.GetContextForSession(sessionId);

        var children = context.GetChildren(path);
        _sender.Send("children:result", new { requestId, path, children });
    }

    // -----------------------------------------------------------------------
    //  Session queue infrastructure
    // -----------------------------------------------------------------------

    private SemaphoreSlim GetSessionLock(string sessionId)
        => _sessionRunspaceLocks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));

    private void EnqueueSessionWork(string sessionId, Func<Task> work)
    {
        var channel = _sessionQueues.GetOrAdd(sessionId,
            _ => Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions { SingleReader = true }));
        channel.Writer.TryWrite(work);
        _sessionDrainTasks.GetOrAdd(sessionId, _ => Task.Run(() => DrainSessionQueue(sessionId, channel.Reader)));
    }

    private async Task DrainSessionQueue(string sessionId, ChannelReader<Func<Task>> reader)
    {
        await foreach (var work in reader.ReadAllAsync())
        {
            var sessionLock = GetSessionLock(sessionId);
            await sessionLock.WaitAsync();
            try
            {
                await work();
            }
            catch (Exception ex)
            {
                DiagnosticLog.Log($"Session {sessionId} queue error: {ex.Message}");
            }
            finally
            {
                sessionLock.Release();
            }
        }
    }

    private void CancelCompletionsForSession(string sessionId)
    {
        if (_completionCtsMap.TryRemove(sessionId, out var cts))
        {
            cts.Cancel();
            cts.Dispose();
        }
    }

    public void Dispose()
    {
        foreach (var cts in _completionCtsMap.Values)
        {
            cts.Cancel();
            cts.Dispose();
        }
        _completionCtsMap.Clear();

        foreach (var channel in _sessionQueues.Values)
            channel.Writer.TryComplete();
        _sessionQueues.Clear();

        foreach (var semaphore in _sessionRunspaceLocks.Values)
            semaphore.Dispose();
        _sessionRunspaceLocks.Clear();
    }
}
