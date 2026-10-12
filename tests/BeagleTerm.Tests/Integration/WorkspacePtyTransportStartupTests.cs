using System.Text;
using BeagleTerm.App;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Verifies that <see cref="WorkspacePtyTransport"/> starts up cleanly through a real
/// in-process <see cref="SessionServer.SessionServer"/> — no SSH or WSL required.
///
/// Tests that:
/// 1. StartAsync sends session.create and sets up both streams with no timing gaps.
/// 2. ReaderStream delivers PTY output forwarded through the JSON-RPC notification pipe.
/// 3. WriterStream sends session.input notifications that reach the remote PTY.
/// 4. ProcessExited fires when the remote session exits (session.exited notification path).
/// 5. Attach mode (RemoteSessionId) reuses an existing remote session.
/// 6. Concurrent PowerShell (ps.execute) and PTY (session.*) traffic share one bridge
///    without interference — the same code path as a real WSL or SSH session.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class WorkspacePtyTransportStartupTests : IClassFixture<InProcessServerClassFixture>, IDisposable
{
    // Every transport a test creates, so it can be KILLED — not merely disposed — when the test
    // ends, pass or fail. WorkspacePtyTransport.Dispose only DETACHES (the remote session must
    // outlive the transport; that is the product contract), so each interactive test used to
    // leave a live pwsh in the class fixture's daemon for the rest of the class. Those idle
    // shells plus their runspaces starved the shared in-process daemon: siblings took 12-13s just
    // for session.create and the output test missed its read deadline. Kill() is what
    // PtySession.Dispose does for a user-closed terminal (session.close, then Dispose).
    private readonly List<WorkspacePtyTransport> _transports = [];
    private readonly ISessionBridge _bridge;
    private readonly TestSessionBridgeManager _manager;

    // Config is arbitrary — TestSessionBridgeManager ignores it and always returns the same bridge.
    private readonly WslTransportConfig _config = new() { Distro = "transport-startup-test" };

    // The in-process server runs on the host OS. Use its native default shell.
    private static string DefaultShell => OperatingSystem.IsWindows() ? "pwsh" : "sh";
    private static string[] InteractiveArgs => OperatingSystem.IsWindows() ? ["-NoProfile"] : [];

    // Args for a fast-exit command that prints a known marker and exits 0.
    private static (string[] args, string marker) FastExitArgs(string m) =>
        OperatingSystem.IsWindows()
            ? (["-NoProfile", "-NonInteractive", "-Command", $"Write-Output '{m}'"], m)
            : (["-c", $"echo {m}"], m);

    public WorkspacePtyTransportStartupTests(InProcessServerClassFixture fixture)
    {
        _bridge = fixture.Bridge;
        _manager = new TestSessionBridgeManager(_bridge);
    }

    private WorkspacePtyTransport CreateTransport()
    {
        var transport = new WorkspacePtyTransport(_manager, _config, "wsl");
        _transports.Add(transport);
        return transport;
    }

    /// <summary>Closes the remote session (session.close) and then disposes, exactly once.</summary>
    private void Reap(WorkspacePtyTransport transport)
    {
        if (!_transports.Remove(transport)) return;
        try { transport.Kill(); }
        finally { transport.Dispose(); }
    }

    public void Dispose()
    {
        foreach (var transport in _transports.ToArray())
            Reap(transport);
    }

    private static string ThreadPoolSnapshot()
    {
        ThreadPool.GetMinThreads(out var minWorkers, out _);
        return $"ThreadPool.ThreadCount={ThreadPool.ThreadCount}, " +
               $"PendingWorkItemCount={ThreadPool.PendingWorkItemCount}, " +
               $"CompletedWorkItemCount={ThreadPool.CompletedWorkItemCount}, MinWorkers={minWorkers}";
    }

    [Fact]
    public async Task StartAsync_StreamsAreNonNull_ImmediatelyAfterStart()
    {
        // Both streams must be assigned by StartAsync — reading session.create response
        // is what triggers stream assignment. No lazy init allowed.
        var transport = CreateTransport();

        await transport.StartAsync(new TransportStartOptions
        {
            Command = DefaultShell,
            Args = InteractiveArgs,
            Cols = 80,
            Rows = 24
        });

        Assert.NotNull(transport.ReaderStream);
        Assert.True(transport.ReaderStream.CanRead,
            "ReaderStream.CanRead must be true immediately after StartAsync");
        Assert.NotNull(transport.WriterStream);
        Assert.True(transport.WriterStream.CanWrite,
            "WriterStream.CanWrite must be true immediately after StartAsync");
    }

    [Fact]
    public async Task StartAsync_Pid_ReflectsRemoteProcess()
    {
        // session.create response includes pid; WorkspacePtyTransport stores it.
        // A positive value confirms the remote server spawned a real process.
        var transport = CreateTransport();

        await transport.StartAsync(new TransportStartOptions
        {
            Command = DefaultShell,
            Args = InteractiveArgs,
            Cols = 80,
            Rows = 24
        });

        Assert.True(transport.Pid > 0,
            $"Expected Pid > 0 from session.create response, got {transport.Pid}. " +
            "The session server must return the PTY process's PID.");

        Reap(transport);
    }

    [Fact]
    public async Task StartAsync_ReaderStream_ReceivesSessionOutput()
    {
        // The notification path: session.create → server spawns PTY → emits 'output'
        // notifications → OnNotification writes to PipeWriter → ReaderStream (PipeReader).
        // No additional initialization needed; first ReadAsync must yield data.
        var (args, marker) = FastExitArgs("ws-transport-read-test");
        var transport = CreateTransport();

        await transport.StartAsync(new TransportStartOptions
        {
            Command = DefaultShell,
            Args = args,
            Cols = 80,
            Rows = 24
        });

        // A generous cap, not a latency budget: this asserts that output ARRIVES through the
        // notification pipe. On a loaded machine the in-process daemon shares the test host's
        // thread pool, and a 20s deadline failed with siblings taking 12-13s for session.create
        // alone. ReadUntilAsync also returns at EOF (the one-shot shell exited), so a healthy run
        // never waits for the cap.
        var readTimeout = TimeSpan.FromSeconds(60);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var output = await TransportStartupHelpers.ReadUntilAsync(
            transport.ReaderStream,
            text => text.Contains(marker),
            readTimeout);
        sw.Stop();

        // The thread-pool snapshot separates "the pipe is broken" (fast EOF, idle pool) from
        // "the host was starved" (full cap, large pending queue).
        Assert.True(output.Contains(marker),
            $"Expected '{marker}' from session output via ReaderStream after {sw.Elapsed.TotalSeconds:0.0}s " +
            $"(cap {readTimeout.TotalSeconds:0}s; {ThreadPoolSnapshot()}). " +
            $"Got {output.Length} chars: {(output.Length > 300 ? output[..300] : output)}");
    }

    [Fact]
    public async Task StartAsync_WriterStream_ForwardsInputToRemoteSession()
    {
        // WriterStream encodes input as base64 and sends a session.input JSON-RPC
        // notification. The server writes it to the PTY master. Must work immediately
        // after StartAsync — no warm-up period.
        const string marker = "ws-transport-write-test";
        var transport = CreateTransport();

        await transport.StartAsync(new TransportStartOptions
        {
            Command = DefaultShell,
            Args = InteractiveArgs,
            Cols = 80,
            Rows = 24
        });

        // Accumulate output in the background before and after sending input.
        var accumulated = new StringBuilder();
        var markerFound = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var readTask = Task.Run(async () =>
        {
            var buf = new byte[4096];
            try
            {
                while (!readCts.Token.IsCancellationRequested)
                {
                    var n = await transport.ReaderStream.ReadAsync(buf, readCts.Token);
                    if (n == 0) break;
                    lock (accumulated)
                        accumulated.Append(Encoding.UTF8.GetString(buf, 0, n));
                    if (accumulated.ToString().Contains(marker))
                    {
                        markerFound.TrySetResult();
                        break;
                    }
                }
            }
            catch (OperationCanceledException) { }
        });

        // ConPTY buffers input; writing before the prompt is safe.
        // Use \r\n on Windows as required by ConPTY / PSReadLine.
        var cmd = OperatingSystem.IsWindows()
            ? $"Write-Output '{marker}'\r\n"
            : $"echo {marker}\n";
        await transport.WriterStream.WriteAsync(Encoding.UTF8.GetBytes(cmd));
        await transport.WriterStream.FlushAsync();

        var completed = await Task.WhenAny(markerFound.Task, Task.Delay(TimeSpan.FromSeconds(20)));
        var snapshot = accumulated.ToString();

        Assert.True(completed == markerFound.Task,
            $"Marker '{marker}' not found in remote session output within timeout. " +
            $"Got {snapshot.Length} chars: {(snapshot.Length > 300 ? snapshot[..300] : snapshot)}");

        await readCts.CancelAsync();
        Reap(transport);
        await readTask.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ProcessExited_FiresWhenRemoteSessionExits()
    {
        // Exercises the session.exited notification → HandleExited → ProcessExited event path.
        // The transport must translate a remote exit notification into a local event with
        // the correct exit code. No timing gaps: the event must fire after StartAsync.
        var (args, _) = FastExitArgs("ws-transport-exit-test");
        var transport = CreateTransport();

        var exitTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.ProcessExited += (_, code) => exitTcs.TrySetResult(code);

        await transport.StartAsync(new TransportStartOptions
        {
            Command = DefaultShell,
            Args = args,
            Cols = 80,
            Rows = 24
        });

        // Drain to prevent PipeWriter backpressure from blocking the session.exited notification.
        var drainTask = TransportStartupHelpers.DrainAsync(
            transport.ReaderStream, TimeSpan.FromSeconds(20));

        var completed = await Task.WhenAny(exitTcs.Task, Task.Delay(TimeSpan.FromSeconds(20)));

        Assert.True(completed == exitTcs.Task,
            "ProcessExited did not fire within timeout after remote session exit.");

        Assert.Equal(0, await exitTcs.Task.WaitAsync(TimeSpan.FromSeconds(1)));
        await drainTask.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Resize_AfterStart_SendsResizeNotification()
    {
        // Resize must be usable immediately after StartAsync.
        // The transport sends session.resize as a fire-and-forget notification.
        var transport = CreateTransport();

        await transport.StartAsync(new TransportStartOptions
        {
            Command = DefaultShell,
            Args = InteractiveArgs,
            Cols = 80,
            Rows = 24
        });

        var ex = Record.Exception(() => transport.Resize(120, 40));
        Assert.Null(ex);

        Reap(transport);
    }

    [Fact]
    public async Task StartAsync_WithAttach_ReusesExistingRemoteSession()
    {
        // Exercises the session.attach path: WorkspacePtyTransport must be able to
        // attach to an existing remote session (RemoteSessionId != null → session.attach RPC).
        // This is the GUI-restart reconnect path.
        //
        // We create + detach the session directly via the bridge (awaited, no fire-and-forget)
        // to avoid the concurrent-write race that occurs when WorkspacePtyTransport.Dispose()
        // fires session.detach without awaiting it.

        // Step 1: create a bare remote session via the bridge.
        var createResponse = await _bridge.SendRequestAsync("session.create", new { cols = 80, rows = 24 });
        Assert.False(createResponse.IsError, $"session.create failed: {createResponse.Error?.Message}");
        var sessionId = createResponse.Result!.Value.GetProperty("sessionId").GetString()!;

        // Step 2: wait for initial output so the session is fully started.
        var outputSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnInit(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Method == "output" &&
                e.Params?.TryGetProperty("sessionId", out var s) == true &&
                s.GetString() == sessionId)
                outputSeen.TrySetResult();
        }
        _bridge.NotificationReceived += OnInit;
        await Task.WhenAny(outputSeen.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        _bridge.NotificationReceived -= OnInit;

        // Step 3: explicitly detach (awaited) so session survives and bridge is free.
        var detachResponse = await _bridge.SendRequestAsync("session.detach", new { sessionId });
        Assert.False(detachResponse.IsError, $"session.detach failed: {detachResponse.Error?.Message}");

        // Step 4: attach via WorkspacePtyTransport using RemoteSessionId.
        var transport = CreateTransport();
        await transport.StartAsync(new TransportStartOptions
        {
            Command = DefaultShell, // ignored in attach mode
            Args = [],
            Cols = 100,
            Rows = 30,
            RemoteSessionId = sessionId
        });

        // After session.attach, both streams must be ready immediately.
        Assert.NotNull(transport.ReaderStream);
        Assert.NotNull(transport.WriterStream);
        Assert.True(transport.ReaderStream.CanRead,
            "ReaderStream.CanRead must be true immediately after session.attach");
        Assert.True(transport.WriterStream.CanWrite,
            "WriterStream.CanWrite must be true immediately after session.attach");

        Reap(transport);
    }

    [Fact]
    public async Task ConcurrentPsAndPtyTraffic_BothSucceedOnSameBridge()
    {
        // Verifies that PowerShell execution (ps.execute → ps.output/ps.complete) and
        // PTY session output (session.create → output notifications) can flow concurrently
        // through the same bridge connection without corrupting either channel.
        //
        // This is the exact multiplexing scenario in the real app: a WSL or SSH bridge
        // carries both the interactive PowerShell channel (for ps.execute) and one or
        // more PTY sessions (for TUI apps) simultaneously.

        var transport = CreateTransport();
        // Connected through sm.connect: ps.execute needs a session manager the daemon holds.
        using var remoteContext = await MultiSessionTestHelpers.ConnectAsync(_manager, _config, "concurrent-test");

        await transport.StartAsync(new TransportStartOptions
        {
            Command = DefaultShell,
            Args = InteractiveArgs,
            Cols = 80,
            Rows = 24
        });

        // Launch PTY read and PS execute concurrently.
        var ptyOutputTask = TransportStartupHelpers.ReadUntilAsync(
            transport.ReaderStream, t => t.Length > 0, TimeSpan.FromSeconds(15));

        var psOutputs = new List<string>();
        var psTask = remoteContext.ExecuteAsync(
            "Write-Output 'concurrent-ps-test'",
            o => psOutputs.Add(o.Content),
            _ => { },
            _ => { });

        await Task.WhenAll(ptyOutputTask, psTask);

        var ptyOutput = await ptyOutputTask;
        Assert.True(ptyOutput.Length > 0,
            "PTY ReaderStream produced no output while PS was executing concurrently. " +
            "Both channels must be functional simultaneously on the same bridge.");

        Assert.True(psOutputs.Any(o => o.Contains("concurrent-ps-test")),
            "PS execution did not produce expected output while PTY session was active. " +
            "Concurrent PS + PTY traffic must not corrupt either channel.");

        Reap(transport);
    }
}
