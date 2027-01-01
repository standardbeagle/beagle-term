using BeagleTerm.Core.Utilities;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text.Json;
using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.Terminal;

/// <summary>
/// App-level Unix domain socket providing JSON-RPC 2.0 access for CLI tools (bctl).
/// One for the entire BeagleTerm instance.
/// Methods: auth, exec, var.get, session.list, job.list, status, widget.get, send, browser, window
/// <para>
/// Two windows of one instance share the path, and the one that started last has it. When that one goes, nobody answers
/// there: its file stays behind after a crash, and is gone after a clean close. So each window looks every few seconds
/// (<see cref="CheckAsync"/>) and binds the path again when nobody answers, or bctl could not reach it any more.
/// </para>
/// </summary>
public sealed class ControlSocket : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, TerminalSocketClient> _clients = new();

    private Socket? _listener;
    private CancellationTokenSource? _acceptCts;
    private Task? _acceptTask;
    private readonly CancellationTokenSource _lifetime = new();
    private Task? _watchTask;
    private bool _refusedBefore;
    private int _disposed;

    /// <summary>How often a window looks whether the path still answers.</summary>
    internal TimeSpan CheckEvery { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>How long a connect may take. One that neither connects nor is refused by then is a busy window, not a gone one.</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

    // Handler delegates wired by MessageRouter
    public Func<string, string?, Task<ControlExecResult>>? ExecHandler { get; set; }
    public Func<string, string?, Task<object?>>? VarGetHandler { get; set; }
    public Func<IReadOnlyList<ControlSessionInfo>>? SessionListHandler { get; set; }
    public Func<string?, Task<IReadOnlyList<object>>>? JobListHandler { get; set; }
    /// <summary>
    /// Async because the status it reports includes the session's working directory, and only the
    /// session can answer that — the GUI process is routinely a different machine than the session
    /// it is attached to, so there is no synchronous local value to read.
    /// </summary>
    public Func<string?, Task<ControlStatusResult>>? StatusHandler { get; set; }
    public Func<string, string?, Task<ObjectData?>>? WidgetGetHandler { get; set; }
    public Action<string, JsonElement>? SendHandler { get; set; }

    /// <summary>
    /// <c>browser</c>: one command for a browser panel (<c>cmd</c>, optional <c>panelId</c>,
    /// <c>args</c>, <c>timeoutMs</c>), answered with whatever the panel returned. The GUI owns the
    /// panels, so this is a round trip to the page; the delegate says how. Throw
    /// <see cref="ControlCommandException"/> for a failure the caller may read; anything else is
    /// reported as a generic internal error.
    /// </summary>
    public Func<JsonElement, CancellationToken, Task<object?>>? BrowserHandler { get; set; }

    /// <summary>
    /// <c>window</c>: one request to the window's overlays and panels (<c>domain</c>, <c>cmd</c>,
    /// <c>args</c>, optional <c>processId</c> / <c>timeoutMs</c>) — the control-socket door to the same
    /// window hub the daemons' <c>window.call</c> reaches, for a CLI on the GUI's own machine. Throw
    /// <see cref="ControlCommandException"/> with a reason from <see cref="WindowCallContract.Reasons"/>.
    /// </summary>
    public Func<JsonElement, CancellationToken, Task<object?>>? WindowHandler { get; set; }

    public string SocketPath { get; }
    public string AuthKey { get; }

    /// <summary>
    /// True once <see cref="StartAsync"/> has bound and is accepting. Callers MUST check this
    /// before advertising the socket (env vars, discovery file): <see cref="StartAsync"/> is
    /// invoked fire-and-forget, so a failure is otherwise invisible and consumers would be handed
    /// a path that never accepts.
    /// </summary>
    public bool IsListening => Volatile.Read(ref _listening) == 1;
    private int _listening;

    /// <summary>The control socket under <paramref name="paths"/> (the process's settings when null).</summary>
    public ControlSocket(Utilities.PathSettings? paths = null)
        : this(Utilities.SocketPathBuilder.Build("control", paths ?? Utilities.PathSettings.Current), paths)
    {
    }

    /// <summary>Test seam: binds an explicit socket path; the discovery file goes under <paramref name="paths"/>.</summary>
    internal ControlSocket(string socketPath, Utilities.PathSettings? paths = null)
    {
        AuthKey = TerminalSocketAuth.GenerateKey();
        SocketPath = socketPath;
        _paths = paths;
    }

    // Where the discovery file goes: the process's settings when null.
    private readonly Utilities.PathSettings? _paths;

    /// <summary>
    /// Starts listening for connections on the Unix domain socket.
    ///
    /// Never throws: every caller fires this without awaiting, so a thrown exception would fault
    /// an unobserved task and vanish. Each step is logged with the step name before giving up —
    /// mirroring <c>SessionServer.StartAsync</c> — and success/failure is reported through
    /// <see cref="IsListening"/> so the caller can decline to advertise a dead socket.
    /// </summary>
    public Task StartAsync()
    {
        if (Bind()) _watchTask = WatchAsync(_lifetime.Token);
        return Task.CompletedTask;
    }

    private bool Bind()
    {
        var step = "init";
        try
        {
            step = "create-directory";
            var dir = Path.GetDirectoryName(SocketPath)!;
            BeagleTerm.Utilities.PrivateDirectory.EnsureSocketDirectory(dir);

            step = "remove-stale-socket";
            if (File.Exists(SocketPath))
            {
                File.Delete(SocketPath);
            }

            step = "bind";
            _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
            _listener.Listen(10);

            if (!OperatingSystem.IsWindows())
            {
                step = "set-socket-mode";
                File.SetUnixFileMode(SocketPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            // Best-effort, like ControlSocketInfo.Read/Delete: the info file is only ONE of the
            // discovery routes (env vars are the other), and it lives at a fixed per-user path that
            // a concurrent instance may momentarily hold. A bound, accepting socket must not be
            // torn down because an optional discovery hint could not be written.
            step = "write-discovery-file";
            try
            {
                ControlSocketInfo.Write(SocketPath, AuthKey, Environment.ProcessId, _paths);
            }
            catch (Exception ex)
            {
                CoreLog.Note("ControlSocket", 
                    $"Control socket discovery file not written: {ex.GetType().Name}: {ex.Message}");
            }

            step = "accept-loop";
            _acceptCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _acceptTask = AcceptLoopAsync(_listener, _acceptCts.Token);

            Volatile.Write(ref _listening, 1);
            return true;
        }
        catch (Exception ex)
        {
            // Leave no half-initialized listener behind, so Dispose and any retry start clean.
            try { _listener?.Dispose(); } catch { }
            _listener = null;
            Volatile.Write(ref _listening, 0);

            CoreLog.Note("ControlSocket", 
                $"Control socket failed to start at step '{step}': {ex.GetType().Name}: {ex.Message}");
            Console.Error.WriteLine(
                $"[beagle] control socket unavailable (step '{step}'): {ex.Message} — " +
                "the bctl CLI and control-socket features will not work this session.");
            return false;
        }
    }

    private async Task WatchAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(CheckEvery, ct).ConfigureAwait(false);
                await CheckAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { /* the window closes */ }
    }

    /// <summary>
    /// Binds the path again when nobody answers on it, and says whether it did. A missing file is enough. A refusal counts
    /// the second time in a row: on Windows a window with a full queue refuses too.
    /// </summary>
    internal async Task<bool> CheckAsync(CancellationToken ct = default)
    {
        if (File.Exists(SocketPath))
        {
            var refused = !await AnswersAsync(ct).ConfigureAwait(false);
            (var again, _refusedBefore) = (refused && _refusedBefore, refused);
            if (!again) return false;
        }
        _refusedBefore = false;
        ct.ThrowIfCancellationRequested();

        // The old listener first: closing it deletes the file at the path, whoever's that is by then.
        _acceptCts?.Cancel();
        _listener?.Dispose();
        _acceptCts?.Dispose();
        _acceptCts = null;
        if (!Bind()) return false;
        CoreLog.Note("ControlSocket", "Nobody answered on the control socket's path any more; this window bound it again");
        return true;
    }

    private async Task<bool> AnswersAsync(CancellationToken ct)
    {
        using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(ProbeTimeout);
        try
        {
            await probe.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath), limit.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) { ct.ThrowIfCancellationRequested(); return true; }
        // Linux: the queue is full.
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.WouldBlock or SocketError.TryAgain) { return true; }
        catch (SocketException) { return false; }
    }

    private Task AcceptLoopAsync(Socket listener, CancellationToken cancellationToken) =>
        SocketAcceptLoop.RunAsync(ct => listener.AcceptAsync(ct), async clientSocket =>
        {
            var client = new TerminalSocketClient(clientSocket);
            if (_clients.TryAdd(client.ConnectionId, client))
            {
                _ = HandleClientAsync(client, _lifetime.Token).ContinueWith(t =>
                {
                    if (t.IsFaulted)
                    {
                        CoreLog.Note("ControlSocket", 
                            $"Control socket client {client.ConnectionId} error: {t.Exception?.InnerException?.Message}");
                    }
                }, TaskScheduler.Default);
            }
            else
            {
                await client.DisposeAsync();
            }
        }, "control socket", cancellationToken);

    private async Task HandleClientAsync(TerminalSocketClient client, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var request = await client.ReadRequestAsync(cancellationToken);
                if (request is null) break;

                await DispatchRequestAsync(client, request, cancellationToken);
            }
        }
        finally
        {
            _clients.TryRemove(client.ConnectionId, out _);
            await client.DisposeAsync();
        }
    }

    private async Task DispatchRequestAsync(TerminalSocketClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (!client.IsAuthenticated && request.Method != "auth")
        {
            if (!request.IsNotification)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.AuthRequired,
                    "Authentication required. Call 'auth' first.", cancellationToken);
            }
            return;
        }

        switch (request.Method)
        {
            case "auth":
                await HandleAuth(client, request, cancellationToken);
                break;

            case "exec":
                await HandleExec(client, request, cancellationToken);
                break;

            case "var.get":
                await HandleVarGet(client, request, cancellationToken);
                break;

            case "session.list":
                await HandleSessionList(client, request, cancellationToken);
                break;

            case "job.list":
                await HandleJobList(client, request, cancellationToken);
                break;

            case "status":
                await HandleStatus(client, request, cancellationToken);
                break;

            case "widget.get":
                await HandleWidgetGet(client, request, cancellationToken);
                break;

            case "send":
                await HandleSend(client, request, cancellationToken);
                break;

            case "browser":
                await HandleBrowser(client, request, cancellationToken);
                break;

            case "window":
                await HandleWindow(client, request, cancellationToken);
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

    private async Task HandleAuth(TerminalSocketClient client, JsonRpcRequest request,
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

    private async Task HandleExec(TerminalSocketClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var command = request.GetStringParam("command");
        if (string.IsNullOrEmpty(command))
        {
            if (!request.IsNotification)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'command' parameter", cancellationToken);
            }
            return;
        }

        if (ExecHandler is null)
        {
            if (!request.IsNotification)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                    "Exec handler not configured", cancellationToken);
            }
            return;
        }

        var sessionId = request.GetStringParam("sessionId");

        try
        {
            var result = await ExecHandler(command, sessionId);
            if (!request.IsNotification)
            {
                await client.WriteResponseAsync(request.Id, result, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            if (!request.IsNotification)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                    ex.Message, cancellationToken);
            }
        }
    }

    private async Task HandleVarGet(TerminalSocketClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var name = request.GetStringParam("name");
        if (string.IsNullOrEmpty(name))
        {
            if (!request.IsNotification)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'name' parameter", cancellationToken);
            }
            return;
        }

        if (VarGetHandler is null)
        {
            if (!request.IsNotification)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                    "Var handler not configured", cancellationToken);
            }
            return;
        }

        var sessionId = request.GetStringParam("sessionId");
        var value = await VarGetHandler(name, sessionId).ConfigureAwait(false);

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new { name, value = SerializeValue(value) }, cancellationToken);
        }
    }

    private async Task HandleSessionList(TerminalSocketClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (!request.IsNotification)
        {
            var sessions = SessionListHandler?.Invoke() ?? [];
            await client.WriteResponseAsync(request.Id, new { sessions }, cancellationToken);
        }
    }

    private async Task HandleJobList(TerminalSocketClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (!request.IsNotification)
        {
            var jobs = JobListHandler is { } listJobs
                ? await listJobs(request.GetStringParam("sessionId")).ConfigureAwait(false)
                : [];
            await client.WriteResponseAsync(request.Id, new { jobs }, cancellationToken);
        }
    }

    private async Task HandleStatus(TerminalSocketClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (!request.IsNotification)
        {
            var sessionId = request.GetStringParam("sessionId");
            var status = StatusHandler is { } handler
                ? await handler.Invoke(sessionId).ConfigureAwait(false)
                : new ControlStatusResult();
            await client.WriteResponseAsync(request.Id, status, cancellationToken);
        }
    }

    private async Task HandleWidgetGet(TerminalSocketClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var id = request.GetStringParam("id");
        if (string.IsNullOrEmpty(id))
        {
            if (!request.IsNotification)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'id' parameter", cancellationToken);
            }
            return;
        }

        if (WidgetGetHandler is null)
        {
            if (!request.IsNotification)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                    "Widget handler not configured", cancellationToken);
            }
            return;
        }

        var sessionId = request.GetStringParam("sessionId");
        var widget = await WidgetGetHandler(id, sessionId).ConfigureAwait(false);

        if (!request.IsNotification)
        {
            if (widget != null)
                await client.WriteResponseAsync(request.Id, widget, cancellationToken);
            else
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"Widget '{id}' not found", cancellationToken);
        }
    }

    private async Task HandleSend(TerminalSocketClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var type = request.GetStringParam("type");
        if (string.IsNullOrEmpty(type))
        {
            if (!request.IsNotification)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'type' parameter", cancellationToken);
            }
            return;
        }

        var data = request.GetParam("data");
        if (!data.HasValue)
        {
            if (!request.IsNotification)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'data' parameter", cancellationToken);
            }
            return;
        }

        SendHandler?.Invoke(type, data.Value.Clone());

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new { sent = true }, cancellationToken);
        }
    }

    private async Task HandleBrowser(TerminalSocketClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        if (string.IsNullOrEmpty(request.GetStringParam("cmd")))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'cmd' parameter", cancellationToken);
            return;
        }

        if (BrowserHandler is null)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                "Browser panels are not available", cancellationToken);
            return;
        }

        try
        {
            var result = await BrowserHandler(request.Params!.Value.Clone(), cancellationToken);
            await client.WriteResponseAsync(request.Id, result, cancellationToken);
        }
        catch (ControlCommandException ex)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError, ex.Message, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The client went away; there is nobody to answer.
        }
        catch (Exception)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                "The browser command failed", cancellationToken);
        }
    }

    private async Task HandleWindow(TerminalSocketClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        if (!WindowCallContract.Domains.Contains(request.GetStringParam("domain") ?? ""))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                WindowCallContract.Reasons["unsupported"], new { reason = "unsupported" }, cancellationToken);
            return;
        }
        if (!WindowCallContract.IsCommandWord(request.GetStringParam("cmd")))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                WindowCallContract.Reasons["invalid"], new { reason = "invalid", detail = "Invalid 'cmd'" }, cancellationToken);
            return;
        }
        if (WindowHandler is null)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                WindowCallContract.Reasons["no-window"], new { reason = "no-window" }, cancellationToken);
            return;
        }

        try
        {
            var result = await WindowHandler(request.Params!.Value.Clone(), cancellationToken);
            await client.WriteResponseAsync(request.Id, result, cancellationToken);
        }
        catch (ControlCommandException ex)
        {
            var reason = WindowCallContract.ReasonOrFailed(ex.Reason);
            object data = ex.Detail is null ? new { reason } : new { reason, detail = ex.Detail };
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                WindowCallContract.Reasons[reason], data, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The client went away; there is nobody to answer.
        }
        catch (Exception)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                WindowCallContract.Reasons["failed"], new { reason = "failed" }, cancellationToken);
        }
    }

    /// <summary>
    /// Serialize an arbitrary value into a JSON-safe representation.
    /// </summary>
    private static object? SerializeValue(object? value)
    {
        if (value is null) return null;
        if (value is string s) return s;
        if (value is bool b) return b;
        if (value is int or long or double or float or decimal) return value;
        if (value is ObjectData od) return od;
        if (value is ObjectData[] arr) return arr;
        if (value is Dictionary<string, ObjectData> dict) return dict;

        // For complex types, try to convert to string
        return value.ToString();
    }


    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        _lifetime.Cancel();
        // First, so that it cannot bind the path again behind this.
        if (_watchTask is not null) await _watchTask.ConfigureAwait(false);

        var disconnectTasks = new List<ValueTask>();
        foreach (var (_, client) in _clients)
        {
            disconnectTasks.Add(client.DisposeAsync());
        }
        foreach (var t in disconnectTasks)
        {
            try { await t; } catch { /* ignore */ }
        }
        _clients.Clear();

        try { _listener?.Close(); } catch { /* ignore */ }
        try { _listener?.Dispose(); } catch { /* ignore */ }

        if (_acceptTask != null)
        {
            try { await _acceptTask.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch { /* ignore */ }
        }

        _acceptCts?.Dispose();

        // Delete socket file
        try
        {
            if (File.Exists(SocketPath))
                File.Delete(SocketPath);
        }
        catch { /* Best-effort cleanup */ }

        // Delete the info file, unless another window of this instance has written its own since.
        if (ControlSocketInfo.Read(_paths) is not { } info || info.AuthKey == AuthKey) ControlSocketInfo.Delete(_paths);
    }
}

/// <summary>
/// Result of executing a command via the control socket.
/// </summary>
public sealed class ControlExecResult
{
    public List<OutputBlock> Outputs { get; set; } = [];
    public List<ObjectData> Objects { get; set; } = [];
    public List<string> Errors { get; set; } = [];
    public bool Success { get; set; }
}

/// <summary>
/// Session info returned by session.list.
/// </summary>
public sealed class ControlSessionInfo
{
    public required string Id { get; set; }
    public required string Name { get; set; }
    public required string Cwd { get; set; }
}

/// <summary>
/// Status result returned by the status method.
/// </summary>
public sealed class ControlStatusResult
{
    public string? Cwd { get; set; }
    public string? GitBranch { get; set; }
    public bool IsRunning { get; set; }
    public int SessionCount { get; set; }
    public int Pid { get; set; }
}

/// <summary>
/// A control-socket command failed in a way the caller may be told about. The message is written for
/// the CLI user and is sent verbatim; every other exception is reported as a generic failure so
/// internals do not leak.
/// </summary>
public sealed class ControlCommandException : Exception
{
    public ControlCommandException(string message) : base(message) { }

    /// <param name="reason">A word from a fixed set the caller can branch on (<see cref="WindowCallContract.Reasons"/>), sent as <c>error.data.reason</c>.</param>
    /// <param name="detail">An optional scrubbed detail, sent as <c>error.data.detail</c>.</param>
    public ControlCommandException(string message, string reason, string? detail = null) : base(message)
    {
        Reason = reason;
        Detail = detail;
    }

    public string? Reason { get; }
    public string? Detail { get; }
}
