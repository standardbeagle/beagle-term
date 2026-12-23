using System.IO.Pipes;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Starts a real SessionServer in-process and connects a SessionBridge via anonymous pipes.
/// No Unix socket, SSH, or WSL required -- pure in-process JSON-RPC round-trips.
/// </summary>
internal sealed class InProcessSessionServer : IAsyncDisposable
{
    private readonly SessionServer.SessionServer _server;
    private readonly SessionBridge _bridge;
    private readonly CancellationTokenSource _cts;
    private readonly Task _clientTask;

    // Pipe streams owned by this instance (disposed on cleanup)
    private readonly AnonymousPipeServerStream _serverToClientPipe;
    private readonly AnonymousPipeClientStream _serverToClientRead;
    private readonly AnonymousPipeServerStream _clientToServerPipe;
    private readonly AnonymousPipeClientStream _clientToServerWrite;

    private int _disposed;
    private readonly List<IDisposable> _extra = [];
    private readonly List<Task> _extraTasks = [];

    /// <summary>The server itself, for a test that checks an answer against the daemon's own state.</summary>
    public SessionServer.SessionServer Server => _server;

    private InProcessSessionServer(
        SessionServer.SessionServer server,
        SessionBridge bridge,
        CancellationTokenSource cts,
        Task clientTask,
        AnonymousPipeServerStream serverToClientPipe,
        AnonymousPipeClientStream serverToClientRead,
        AnonymousPipeServerStream clientToServerPipe,
        AnonymousPipeClientStream clientToServerWrite)
    {
        _server = server;
        _bridge = bridge;
        _cts = cts;
        _clientTask = clientTask;
        _serverToClientPipe = serverToClientPipe;
        _serverToClientRead = serverToClientRead;
        _clientToServerPipe = clientToServerPipe;
        _clientToServerWrite = clientToServerWrite;
    }

    /// <summary>
    /// Creates a wired-up in-process session server and returns the bridge for client use.
    /// The bridge is already reading and authenticated; callers can send requests immediately.
    /// </summary>
    public static async Task<(InProcessSessionServer server, ISessionBridge bridge)> CreateAsync()
    {
        // Direction 1: server writes -> client reads
        var serverToClientPipe = new AnonymousPipeServerStream(PipeDirection.Out);
        var serverToClientRead = new AnonymousPipeClientStream(
            PipeDirection.In, serverToClientPipe.ClientSafePipeHandle);

        // Direction 2: client writes -> server reads
        var clientToServerPipe = new AnonymousPipeServerStream(PipeDirection.In);
        var clientToServerWrite = new AnonymousPipeClientStream(
            PipeDirection.Out, clientToServerPipe.ClientSafePipeHandle);

        // Server side: reads from clientToServer pipe, writes to serverToClient pipe
        var serverReader = new StreamReader(clientToServerPipe);
        var serverWriter = new StreamWriter(serverToClientPipe) { AutoFlush = true };
        var serverClient = new SessionServer.ServerClient(serverReader, serverWriter);

        // Client side: reads from serverToClient pipe, writes to clientToServer pipe
        var clientReader = new StreamReader(serverToClientRead);
        var clientWriter = new StreamWriter(clientToServerWrite) { AutoFlush = true };
        var bridge = new SessionBridge(clientReader, clientWriter, "in-process");
        bridge.StartReading();

        // Start the server (no socket listener needed -- we inject the client directly)
        // Never the parameterless constructor: it opens and migrates the developer's real
        // desktops.db (and registry, and transcripts). This one keeps all of it in a temp dir.
        var server = SessionServer.SessionServer.CreateIsolatedForTests();
        var cts = new CancellationTokenSource();
        var clientTask = server.HandleStreamClientAsync(serverClient, cts.Token);

        // Authenticate the bridge using the server's auth key
        var authResponse = await bridge.SendRequestAsync("auth", new { key = server.AuthKey });
        if (authResponse.IsError)
            throw new InvalidOperationException(
                $"In-process auth failed: {authResponse.Error?.Message}");

        var wrapper = new InProcessSessionServer(
            server, bridge, cts, clientTask,
            serverToClientPipe, serverToClientRead,
            clientToServerPipe, clientToServerWrite);

        return (wrapper, bridge);
    }

    /// <summary>
    /// Another client of the same daemon (a second window, a phone's web host), authenticated and reading. Its pipes
    /// and its handler end with this server.
    /// </summary>
    public async Task<ISessionBridge> ConnectAnotherAsync()
    {
        var serverToClientPipe = new AnonymousPipeServerStream(PipeDirection.Out);
        var serverToClientRead = new AnonymousPipeClientStream(PipeDirection.In, serverToClientPipe.ClientSafePipeHandle);
        var clientToServerPipe = new AnonymousPipeServerStream(PipeDirection.In);
        var clientToServerWrite = new AnonymousPipeClientStream(PipeDirection.Out, clientToServerPipe.ClientSafePipeHandle);
        var serverClient = new SessionServer.ServerClient(new StreamReader(clientToServerPipe),
            new StreamWriter(serverToClientPipe) { AutoFlush = true });
        var bridge = new SessionBridge(new StreamReader(serverToClientRead),
            new StreamWriter(clientToServerWrite) { AutoFlush = true }, "in-process-" + _extra.Count);
        bridge.StartReading();
        lock (_extra)
        {
            _extra.AddRange([bridge, clientToServerWrite, serverToClientRead, serverToClientPipe, clientToServerPipe]);
            _extraTasks.Add(_server.HandleStreamClientAsync(serverClient, _cts.Token));
        }
        var auth = await bridge.SendRequestAsync("auth", new { key = _server.AuthKey });
        if (auth.IsError) throw new InvalidOperationException($"In-process auth failed: {auth.Error?.Message}");
        return bridge;
    }

    /// <summary>The first client goes away, as a closed window does: its connection ends and the daemon runs on.</summary>
    public async Task FirstClientLeavesAsync()
    {
        _bridge.Dispose();
        await _clientToServerWrite.DisposeAsync();
        await _serverToClientRead.DisposeAsync();
        await _clientTask.WaitAsync(TestTimeouts.Hang);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        // Signal the server to stop processing
        await _cts.CancelAsync();

        lock (_extra)
            foreach (var d in _extra) { try { d.Dispose(); } catch { } }
        try { await Task.WhenAll(_extraTasks).WaitAsync(TestTimeouts.Hang); }
        catch { }

        // Dispose the bridge (closes read loop, cancels pending requests)
        _bridge.Dispose();

        // Close pipe streams to unblock any pending reads
        try { _clientToServerWrite.Dispose(); } catch { }
        try { _serverToClientRead.Dispose(); } catch { }
        try { _serverToClientPipe.Dispose(); } catch { }
        try { _clientToServerPipe.Dispose(); } catch { }

        // Wait for the server client handler to finish
        try { await _clientTask.WaitAsync(TestTimeouts.Hang); }
        catch { }

        // Dispose the server (cleans up sessions, PS hosts)
        await _server.DisposeAsync();

        _cts.Dispose();
    }
}

[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class InProcessSessionServerTests : IClassFixture<InProcessServerClassFixture>
{
    private readonly ISessionBridge _bridge;

    public InProcessSessionServerTests(InProcessServerClassFixture fixture)
    {
        _bridge = fixture.Bridge;
    }

    [Fact]
    public async Task SessionList_ReturnsArray()
    {
        var response = await _bridge.SendRequestAsync("session.list");

        Assert.False(response.IsError);
        Assert.NotNull(response.Result);

        var sessions = response.Result!.Value.GetProperty("sessions");
        Assert.Equal(JsonValueKind.Array, sessions.ValueKind);
    }

    [Fact]
    public async Task PsExecute_ReturnsOutputAndComplete()
    {
        var allNotifications = new List<(string method, string raw)>();
        var completeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            allNotifications.Add((e.Method, e.Params?.GetRawText() ?? "null"));

            if (e.Method == "ps.complete")
                completeTcs.TrySetResult();
        }

        _bridge.NotificationReceived += OnNotification;

        try
        {
            var response = await _bridge.SendRequestAsync("ps.execute",
                new { command = "'hello-from-test'" });

            Assert.False(response.IsError, $"ps.execute failed: {response.Error?.Message}");

            // Wait for ps.complete with diagnostic output on timeout
            var completed = await Task.WhenAny(completeTcs.Task, Task.Delay(TestTimeouts.Hang));
            if (completed != completeTcs.Task)
            {
                var diag = string.Join("\n", allNotifications.Select(n => $"  {n.method}: {n.raw[..Math.Min(200, n.raw.Length)]}"));
                Assert.Fail($"Timed out waiting for ps.complete. Notifications received ({allNotifications.Count}):\n{diag}");
            }

            // Verify we received some output notification
            Assert.True(allNotifications.Any(n => n.method is "ps.output" or "ps.object"),
                "Expected ps.output or ps.object notification");
        }
        finally
        {
            _bridge.NotificationReceived -= OnNotification;
        }
    }

    [Fact]
    public async Task PsExecute_ReceivesPsObjectNotifications()
    {
        var objects = new List<JsonElement>();
        var completeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Params is not { } p) return;

            switch (e.Method)
            {
                case "ps.object":
                    if (p.TryGetProperty("data", out var dataEl))
                        objects.Add(dataEl.Clone());
                    break;
                case "ps.complete":
                    completeTcs.TrySetResult();
                    break;
            }
        }

        _bridge.NotificationReceived += OnNotification;

        try
        {
            var response = await _bridge.SendRequestAsync("ps.execute",
                new { command = "Get-Item /" });

            Assert.False(response.IsError, $"ps.execute failed: {response.Error?.Message}");

            await completeTcs.Task.WaitAsync(TestTimeouts.Hang);

            // Get-Item / should produce at least one ps.object notification
            Assert.NotEmpty(objects);
        }
        finally
        {
            _bridge.NotificationReceived -= OnNotification;
        }
    }

    [Fact]
    public async Task PsGetCompletions_ReturnsCompletions()
    {
        var response = await _bridge.SendRequestAsync("ps.getCompletions",
            new { input = "Get-Chi", cursorPosition = 7 });

        Assert.False(response.IsError, $"ps.getCompletions failed: {response.Error?.Message}");
        Assert.NotNull(response.Result);

        // Should return a completion result (might be null if no match, but shouldn't error)
        if (response.Result!.Value.ValueKind != JsonValueKind.Null)
        {
            // Verify structure has expected fields
            var result = response.Result.Value;
            Assert.True(
                result.TryGetProperty("replacementIndex", out _) ||
                result.TryGetProperty("completions", out _),
                "Completion result should have replacementIndex or completions");
        }
    }

    [Fact]
    public async Task PsResolveCommand_LsNeverRecommendsPty()
    {
        // ls is a known PS alias — must always resolve to PS-native (Get-ChildItem),
        // never to PTY. The fast path in HandlePsResolveCommand returns false immediately
        // without waiting for PS runspace initialization.
        var response = await _bridge.SendRequestAsync("ps.resolveCommand",
            new { command = "ls" });

        Assert.False(response.IsError, $"ps.resolveCommand failed: {response.Error?.Message}");
        Assert.NotNull(response.Result);

        var result = response.Result!.Value;
        Assert.True(result.TryGetProperty("recommendPty", out var recEl),
            "Response missing 'recommendPty' field");
        Assert.False(recEl.GetBoolean(),
            "ls is a known PS alias and must have recommendPty=false — " +
            "ls in WSL must use PowerShell Get-ChildItem, not a native PTY");
    }

    [Fact]
    public async Task PsExecute_GetChildItem_ProducesObjectNotifications()
    {
        // Verifies the exact code path a user triggers when typing "ls" in a WSL or local session:
        // ps.execute { command: "ls" } → session server resolves ls → Get-ChildItem alias →
        // emits ps.object notifications with filesystem TypeNames.
        //
        // This is the integration layer below the E2E test. If this fails, ls in any PS session fails.
        var objects = new List<JsonElement>();
        var errors = new List<string>();
        var completeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Params is not { } p) return;
            switch (e.Method)
            {
                case "ps.object":
                    if (p.TryGetProperty("data", out var dataEl))
                        objects.Add(dataEl.Clone());
                    break;
                case "ps.error":
                    if (p.TryGetProperty("error", out var errEl))
                        errors.Add(errEl.GetString() ?? "unknown error");
                    break;
                case "ps.complete":
                    completeTcs.TrySetResult();
                    break;
            }
        }

        _bridge.NotificationReceived += OnNotification;
        try
        {
            // Run "ls" — in PowerShell ls is a built-in alias for Get-ChildItem.
            // The session server must resolve it and produce filesystem objects.
            var response = await _bridge.SendRequestAsync("ps.execute",
                new { command = "ls /" });

            Assert.False(response.IsError, $"ps.execute failed: {response.Error?.Message}");

            await completeTcs.Task.WaitAsync(TestTimeouts.Hang);

            // No errors — if there are ps.error notifications the command failed.
            Assert.True(errors.Count == 0,
                $"ls / produced {errors.Count} error(s): {string.Join("; ", errors)}");

            // Must have received at least one filesystem object.
            // DirectoryInfo/FileInfo are the expected types for Get-ChildItem /.
            Assert.NotEmpty(objects);

            // When PsBash is loaded, ls resolves to Invoke-BashLs which emits
            // PsBash.LsEntry objects. Without PsBash, ls resolves to Get-ChildItem
            // which emits FileInfo/DirectoryInfo. Both are valid filesystem objects.
            var hasExpectedType = objects.Any(o =>
                o.TryGetProperty("typeName", out var tn) &&
                tn.GetString() is { } name &&
                (name.Contains("FileInfo") || name.Contains("DirectoryInfo") ||
                 name.Contains("LsEntry")));

            Assert.True(hasExpectedType,
                $"Expected FileInfo, DirectoryInfo, or LsEntry objects from 'ls /'. " +
                $"Got {objects.Count} objects with TypeNames: " +
                string.Join(", ", objects.Select(o =>
                    o.TryGetProperty("typeName", out var t) ? t.GetString() : "(none)")));
        }
        finally
        {
            _bridge.NotificationReceived -= OnNotification;
        }
    }

    [Fact]
    public async Task SessionList_IncludesPsSessionsAfterExecute()
    {
        // Execute a command to force PS host creation
        var completeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Method == "ps.complete") completeTcs.TrySetResult();
        }
        _bridge.NotificationReceived += OnNotification;
        try
        {
            var execResponse = await _bridge.SendRequestAsync("ps.execute",
                new { command = "'hello'" });
            Assert.False(execResponse.IsError);
            await completeTcs.Task.WaitAsync(TestTimeouts.Hang);
        }
        finally
        {
            _bridge.NotificationReceived -= OnNotification;
        }

        // Now list sessions — should include a PS session
        var response = await _bridge.SendRequestAsync("session.list");
        Assert.False(response.IsError);

        var sessions = response.Result!.Value.GetProperty("sessions");
        Assert.True(sessions.GetArrayLength() >= 1,
            $"Expected at least 1 session, got {sessions.GetArrayLength()}");

        // Find the PS session
        var psSession = sessions.EnumerateArray()
            .FirstOrDefault(s => s.GetProperty("type").GetString() == "ps");
        Assert.NotEqual(default, psSession);
        Assert.Equal("ps", psSession.GetProperty("type").GetString());
        Assert.True(psSession.TryGetProperty("sessionId", out _), "Missing sessionId");
        Assert.True(psSession.TryGetProperty("name", out _), "Missing name");
        Assert.True(psSession.TryGetProperty("cwd", out _), "Missing cwd");
        Assert.True(psSession.TryGetProperty("createdAt", out var createdAt), "Missing createdAt");

        // createdAt should be a valid ISO 8601 timestamp
        Assert.True(DateTime.TryParse(createdAt.GetString(), out _),
            $"createdAt is not a valid date: {createdAt.GetString()}");
    }

    [Fact]
    public async Task SessionList_PtySessionsHaveTypeField()
    {
        // session.list with no PTY sessions should still return empty (PTY creation
        // requires platform PTY support which may not be available in test).
        // This test verifies the response shape hasn't broken.
        var response = await _bridge.SendRequestAsync("session.list");
        Assert.False(response.IsError);

        var sessions = response.Result!.Value.GetProperty("sessions");
        Assert.Equal(JsonValueKind.Array, sessions.ValueKind);

        // All sessions (if any) must have a "type" field
        foreach (var session in sessions.EnumerateArray())
        {
            Assert.True(session.TryGetProperty("type", out var typeEl),
                "Every session must have a 'type' field");
            var type = typeEl.GetString();
            Assert.True(type is "pty" or "ps",
                $"Session type must be 'pty' or 'ps', got '{type}'");
        }
    }

    [Fact]
    public async Task UnknownMethod_ReturnsMethodNotFound()
    {
        var response = await _bridge.SendRequestAsync("nonexistent.method");

        Assert.True(response.IsError);
        Assert.Equal(JsonRpcProtocol.MethodNotFound, response.Error!.Code);
    }

    [Fact]
    public async Task PsExecute_MissingCommand_ReturnsError()
    {
        var response = await _bridge.SendRequestAsync("ps.execute", new { });

        Assert.True(response.IsError);
        Assert.Equal(JsonRpcProtocol.InvalidParams, response.Error!.Code);
    }

    [Fact]
    public async Task ProcessRun_EchoCommand_ReturnsStdout()
    {
        var (command, arguments) = OperatingSystem.IsWindows()
            ? ("cmd", "/c echo hello-process-run")
            : ("echo", "hello-process-run");

        var response = await _bridge.SendRequestAsync("process.run",
            new { command, arguments });

        Assert.False(response.IsError, $"process.run failed: {response.Error?.Message}");
        Assert.NotNull(response.Result);

        var result = response.Result!.Value;
        Assert.Equal(0, result.GetProperty("exitCode").GetInt32());
        Assert.Contains("hello-process-run", result.GetProperty("stdout").GetString());
    }

    [Fact]
    public async Task ProcessRun_MissingCommand_ReturnsInvalidParams()
    {
        var response = await _bridge.SendRequestAsync("process.run", new { });

        Assert.True(response.IsError);
        Assert.Equal(JsonRpcProtocol.InvalidParams, response.Error!.Code);
        Assert.Contains("command", response.Error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProcessRun_ShellMetacharacter_RejectsCommand()
    {
        var response = await _bridge.SendRequestAsync("process.run",
            new { command = "echo; rm -rf /", arguments = "" });

        Assert.True(response.IsError);
        Assert.Equal(JsonRpcProtocol.InvalidParams, response.Error!.Code);
        Assert.Contains("disallowed", response.Error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProcessRun_PipeCharacter_RejectsCommand()
    {
        var response = await _bridge.SendRequestAsync("process.run",
            new { command = "cat|nc", arguments = "" });

        Assert.True(response.IsError);
        Assert.Equal(JsonRpcProtocol.InvalidParams, response.Error!.Code);
    }

    [Fact]
    public async Task ProcessRun_PathTraversal_RejectsCommand()
    {
        var response = await _bridge.SendRequestAsync("process.run",
            new { command = "../../bin/sh", arguments = "" });

        Assert.True(response.IsError);
        Assert.Equal(JsonRpcProtocol.InvalidParams, response.Error!.Code);
    }

    [Fact]
    public async Task ProcessRun_NonZeroExitCode_ReturnsExitCode()
    {
        var (command, arguments) = OperatingSystem.IsWindows()
            ? ("cmd", "/c exit 1")
            : ("false", "");

        var response = await _bridge.SendRequestAsync("process.run",
            new { command, arguments });

        Assert.False(response.IsError, $"process.run errored: {response.Error?.Message}");
        Assert.NotNull(response.Result);

        var result = response.Result!.Value;
        Assert.NotEqual(0, result.GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public async Task ProcessRun_StderrCapture_ReturnsStderr()
    {
        var (command, arguments) = OperatingSystem.IsWindows()
            ? ("cmd", "/c dir nonexistent-path-for-test-1234")
            : ("ls", "/nonexistent-path-for-test-1234");

        var response = await _bridge.SendRequestAsync("process.run",
            new { command, arguments });

        Assert.False(response.IsError, $"process.run errored: {response.Error?.Message}");
        Assert.NotNull(response.Result);

        var result = response.Result!.Value;
        var stderr = result.GetProperty("stderr").GetString() ?? "";
        Assert.False(string.IsNullOrEmpty(stderr),
            "Expected stderr output from command on non-existent path");
    }

    [Fact]
    public async Task ProcessRun_WithWorkingDirectory_UsesSpecifiedCwd()
    {
        // A directory that exists for the whole run: the run's own temp root.
        var tempDir = TestTemp.Root.TrimEnd(Path.DirectorySeparatorChar);
        var (command, arguments) = OperatingSystem.IsWindows()
            ? ("cmd", "/c cd")
            : ("pwd", "");

        var response = await _bridge.SendRequestAsync("process.run",
            new { command, arguments, cwd = tempDir });

        Assert.False(response.IsError, $"process.run failed: {response.Error?.Message}");
        Assert.NotNull(response.Result);

        var result = response.Result!.Value;
        Assert.Equal(0, result.GetProperty("exitCode").GetInt32());
        Assert.Contains(tempDir, result.GetProperty("stdout").GetString());
    }
}
