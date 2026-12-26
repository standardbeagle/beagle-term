using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A client disconnect RELEASES: it must not cancel the work a handler is already doing, because
/// that work belongs to the session (the tmux contract), not to the connection that asked for it.
///
/// <para>
/// 73e2476 added <c>await connection.CancelAsync()</c> to the client teardown <c>finally</c>, so
/// every handler — dispatched with the connection's token — was cancelled the moment its client
/// went away. The concrete damage: an in-flight <c>acp.create</c> threw
/// <see cref="OperationCanceledException"/> mid-handshake and rolled the chat back instead of
/// leaving it detached, and <c>file.write</c> could be cut inside
/// <c>File.WriteAllBytesAsync</c>, leaving a truncated file. A disconnect must drain started work
/// and drop only what has not started.
/// </para>
/// <para>
/// The agent is the same <c>Fixtures/mock-acp.js</c> the reconnect tests use, so node is required
/// and the test skips rather than lying when it is absent.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class ClientDisconnectSurvivalTests : IAsyncLifetime
{
    private BeagleTerm.SessionServer.SessionServer _server = null!;
    private int _requestId;

    public async Task InitializeAsync()
    {
        _server = new BeagleTerm.SessionServer.SessionServer(port: 9110);
        await _server.StartLocalAsync();
    }

    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    private sealed class Conn : IAsyncDisposable
    {
        public required NetworkStream Stream { get; init; }
        public required StreamReader Reader { get; init; }
        public required StreamWriter Writer { get; init; }

        public ValueTask DisposeAsync()
        {
            Writer.Dispose();
            Reader.Dispose();
            Stream.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private async Task<Conn> ConnectAsync()
    {
        var stream = await UdsTestClient.ConnectAsync(_server.LocalSocketPath);
        return new Conn
        {
            Stream = stream,
            Reader = new StreamReader(stream, leaveOpen: true),
            Writer = new StreamWriter(stream, leaveOpen: true) { AutoFlush = true },
        };
    }

    /// <summary>
    /// A client stops being a holder the moment its read loop ends — BEFORE the bounded handler
    /// drain and the disconnect cleanup that follow, during which it is still registered. Every
    /// takeover check reads <see cref="ServerClient.IsLiveHolder"/>, so a restore arriving in that
    /// window is not refused on behalf of a client that will never send another byte.
    /// </summary>
    [Fact]
    public async Task AClientIsNoLongerALiveHolder_OnceItsReadLoopEnds_BeforeCleanup()
    {
        var clients = GetPrivate<System.Collections.Concurrent.ConcurrentDictionary<string, ServerClient>>(_server, "_clients");
        var conn = await ConnectAsync();
        await conn.Writer.WriteLineAsync(JsonRpcProtocol.SerializeRequest(Interlocked.Increment(ref _requestId), "health"));
        Assert.NotNull(await conn.Reader.ReadLineAsync().WaitAsync(TestTimeouts.Hang));
        var client = Assert.Single(clients.Values);
        Assert.True(client.IsLiveHolder);

        var observed = new TaskCompletionSource<(bool Live, bool Registered)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.ClientDisconnectObservedForTest = () =>
        {
            _server.ClientDisconnectObservedForTest = null;
            observed.TrySetResult((client.IsLiveHolder, clients.ContainsKey(client.Id)));
        };
        await conn.DisposeAsync();

        var (live, registered) = await observed.Task.WaitAsync(TestTimeouts.Hang);
        Assert.True(registered, "the window under test is the one before the client is deregistered");
        Assert.False(live);
    }

    [SkippableFact]
    public async Task AcpCreateInFlight_SurvivesDisconnectAsDetachedAndAttachable()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");

        var handler = GetPrivate<AcpRpcHandler>(_server, "_acpHandler");
        var service = GetPrivate<BeagleTerm.Acp.AcpService>(handler, "_acp");
        var journal = GetPrivate<AgentSessionJournal>(handler, "_journal");

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.CreateReservedForTest = async () =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(TestTimeouts.Hang);
        };
        try
        {
            var first = await ConnectAsync();
            _ = SendRawAsync(first, "acp.create", new
            {
                sessionId = "client-drop", correlationId = "corr-drop",
                command, cwd = AppContext.BaseDirectory,
            });

            // Mid-handshake: reserved, not yet committed. The handshake itself is held here.
            await entered.Task.WaitAsync(TestTimeouts.Hang);

            var observed = BeforeDisconnect(async () =>
            {
                await first.DisposeAsync();
                await _disconnected.Task.WaitAsync(TestTimeouts.Hang);
            });
            await observed;

            // Release the handshake AFTER the daemon has observed EOF and raised the
            // connection-scoped cancellation. Pre-fix, that cancellation reaches the handler and
            // acp.create throws, rolls back and the chat is gone.
            release.TrySetResult();

            var deadline = DateTime.UtcNow + TestTimeouts.Hang;
            while (!service.HasSession("client-drop") && DateTime.UtcNow < deadline)
                await Task.Delay(50);

            Assert.True(service.HasSession("client-drop"),
                "the agent must finish being created even though its launching client went away");
            Assert.True(journal.TryGet("client-drop", out var entry));
            Assert.Null(entry.ExitedAt);

            // Cleanup runs after the drain, so the detached chat may not have been released the
            // instant the session appeared. Poll for the detach rather than race it.
            while (journal.OwnerOf("client-drop") is not null && DateTime.UtcNow < deadline)
                await Task.Delay(50);

            var second = await ConnectAsync();
            await using var secondLifetime = second;
            var listed = await RequestAsync(second, "acp.list");
            var session = Assert.Single(
                listed.GetProperty("result").GetProperty("sessions").EnumerateArray().ToList(),
                s => s.GetProperty("sessionId").GetString() == "client-drop");
            Assert.False(session.GetProperty("exited").GetBoolean(), "the agent must still be running");

            // The disconnect cleanup waits 5 s for the create, then detaches the chat. A create that takes longer (a busy
            // runner) is not committed yet, and the daemon refuses an attach with "still being created; retry after
            // creation finishes". Any other refusal is a failure at once.
            var attached = await RequestAsync(second, "acp.attach",
                new { sessionId = "client-drop", correlationId = "corr-reattach" });
            while (attached.TryGetProperty("error", out var refused) && DateTime.UtcNow < deadline
                   && refused.GetProperty("message").GetString()!.Contains("still being created", StringComparison.Ordinal))
            {
                await Task.Delay(50);
                attached = await RequestAsync(second, "acp.attach",
                    new { sessionId = "client-drop", correlationId = "corr-reattach" });
            }
            Assert.False(attached.TryGetProperty("error", out var error), $"the detached chat must be attachable: {error}");
        }
        finally
        {
            handler.CreateReservedForTest = null;
            release.TrySetResult();
            _disconnected.TrySetResult();
        }
    }

    [Fact]
    public async Task FileWriteInFlight_CompletesAcrossDisconnect()
    {
        var handler = GetPrivate<FileRpcHandler>(_server, "_fileHandler");
        using var temp = TestTempDir.Create("disconnect");
        var dir = temp.Path;
        var target = Path.Combine(dir, "payload.bin");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.BeforeWriteForTest = _ =>
        {
            entered.TrySetResult();
            return release.Task;
        };
        try
        {
            var client = await ConnectAsync();
            _ = SendRawAsync(client, "file.write",
                new { path = target, content = "keep-me-intact", cwd = dir });
            await entered.Task.WaitAsync(TestTimeouts.Hang);

            await BeforeDisconnect(async () =>
            {
                await client.DisposeAsync();
                await _disconnected.Task.WaitAsync(TestTimeouts.Hang);
            });

            release.TrySetResult();

            var deadline = DateTime.UtcNow + TestTimeouts.Hang;
            while (!File.Exists(target) && DateTime.UtcNow < deadline)
                await Task.Delay(50);

            Assert.True(File.Exists(target), "the write must not be cancelled by the disconnect");
            Assert.Equal("keep-me-intact", SharedFile.ReadAllText(target));
        }
        finally
        {
            handler.BeforeWriteForTest = null;
            release.TrySetResult();
            _disconnected.TrySetResult();
        }
    }

    [Fact]
    public async Task QueuedRequestThatNeverStarted_IsDroppedOnDisconnect()
    {
        var hookStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        _server.DispatchFaultHookForTest = async request =>
        {
            if (request.Method != "session.input") return;
            if (Interlocked.Increment(ref calls) == 1)
            {
                hookStarted.TrySetResult();
                await releaseFirst.Task.WaitAsync(TestTimeouts.Hang);
            }
        };
        try
        {
            var client = await ConnectAsync();

            // Authenticate first: ordering keys for unauthenticated requests all collapse to
            // "auth", and the first request would otherwise flip the flag so the second landed on
            // a different chain and never queued behind it.
            await RequestAsync(client, "health");

            // First request owns the chain and is held inside the handler. The second is admitted
            // behind it on the same ordering key and has not started.
            _ = SendRawAsync(client, "session.input", new { sessionId = "chain", data = "first" });
            await hookStarted.Task.WaitAsync(TestTimeouts.Hang);
            _ = SendRawAsync(client, "session.input", new { sessionId = "chain", data = "second" });
            await Task.Delay(200);

            await BeforeDisconnect(async () =>
            {
                await client.DisposeAsync();
                await _disconnected.Task.WaitAsync(TestTimeouts.Hang);
            });

            releaseFirst.TrySetResult();
            await Task.Delay(500);

            Assert.Equal(1, calls);
        }
        finally
        {
            _server.DispatchFaultHookForTest = null;
            releaseFirst.TrySetResult();
            _disconnected.TrySetResult();
        }
    }

    private TaskCompletionSource _disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Installs a one-shot hook that completes when the daemon reaches its teardown <c>finally</c>
    /// (just before it cancels the connection token), so a test can drop a client and know the
    /// cancellation has been raised before releasing a held handler — no timing race.
    /// </summary>
    private Task BeforeDisconnect(Func<Task> dropClient)
    {
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.ClientDisconnectObservedForTest = () =>
        {
            _server.ClientDisconnectObservedForTest = null;
            _disconnected.TrySetResult();
            observed.TrySetResult();
        };
        return DropAndWait(dropClient, observed);
    }

    private static async Task DropAndWait(Func<Task> dropClient, TaskCompletionSource observed)
    {
        // Run the drop concurrently: the teardown finally runs on the daemon's read-loop task.
        _ = Task.Run(dropClient);
        await observed.Task.WaitAsync(TestTimeouts.Hang);
    }

    private async Task<JsonElement> RequestAsync(Conn conn, string method, object? parameters = null)
    {
        var id = Interlocked.Increment(ref _requestId);
        await SendRawAsync(conn, method, parameters, id);
        using var timeout = TestTimeouts.HangToken();
        while (true)
        {
            var line = await conn.Reader.ReadLineAsync(timeout.Token);
            Assert.NotNull(line);
            var el = JsonDocument.Parse(line!).RootElement.Clone();
            if (el.TryGetProperty("id", out var replyId) && replyId.GetInt32() == id) return el;
        }
    }

    private async Task SendRawAsync(Conn conn, string method, object? parameters, int? id = null)
    {
        var requestId = id ?? Interlocked.Increment(ref _requestId);
        await conn.Writer.WriteLineAsync(parameters is null
            ? JsonRpcProtocol.SerializeRequest(requestId, method)
            : JsonRpcProtocol.SerializeRequest(requestId, method, parameters));
    }

    private static T GetPrivate<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    private static string? MockAcpCommand()
    {
        var script = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "mock-acp.js"));
        if (!File.Exists(script) || script.Contains(' ')) return null;

        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                WorkingDirectory = AppContext.BaseDirectory,
                FileName = BeagleTerm.Utilities.LaunchDirectory.Program("node"),
                Arguments = "--version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is null) return null;
            p.WaitForExit(5000);
            if (!p.HasExited || p.ExitCode != 0) return null;
        }
        catch { return null; }

        return $"node {script}";
    }
}
