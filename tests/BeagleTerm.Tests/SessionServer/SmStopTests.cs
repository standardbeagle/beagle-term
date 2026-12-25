using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

[Collection("IntegrationServer")]
public sealed class SmStopTests : IAsyncLifetime
{
    // A PATH, never a bare name: these tests stub the PTY provider, and on Unix a bare name nothing
    // can find is refused by name before any provider runs (SpawnCommandResolver.ThrowIfUnresolvedForPty).
    private const string StubbedProgram = "/stubbed/program";

    private readonly ConcurrentDictionary<string, SessionManagerInstance> _managers = new();
    private readonly ConcurrentDictionary<string, HashSet<string>> _clients = new();
    private readonly ConcurrentDictionary<string, string> _index = new();
    private readonly MemoryStream _output = new();
    private readonly ServerClient _client;
    private readonly SessionManagerRegistry _registry;
    private readonly SmRpcHandler _handler;

    public SmStopTests()
    {
        _client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true });
        _registry = new SessionManagerRegistry(_managers, _clients, _index);
        _handler = new SmRpcHandler(_registry);
    }

    private Task<JsonElement> Call(string method, object payload, SmRpcHandler? handler = null) => CallAs(_client, method, payload, handler);

    /// <summary>Another client of this daemon. Its replies go where the first one's go: one asks at a time.</summary>
    private ServerClient NewClient() => new(new StreamReader(new MemoryStream()),
        new StreamWriter(_output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });

    private async Task<JsonElement> CallAs(ServerClient caller, string method, object payload, SmRpcHandler? handler = null)
    {
        _output.SetLength(0);
        await (handler ?? _handler).HandleAsync(method, caller,
            new JsonRpcRequest(1L, method, JsonSerializer.SerializeToElement(payload)), CancellationToken.None);
        // The reply is the frame carrying `result`/`error`. A call can also emit notifications on
        // the same client (a stop that gives up a stuck pipeline settles its execution with an
        // sm.* notification), so pick the reply rather than parsing the whole stream as one value.
        var frames = Encoding.UTF8.GetString(_output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var frame in frames.Reverse())
        {
            var root = JsonDocument.Parse(frame).RootElement;
            if (root.TryGetProperty("result", out _) || root.TryGetProperty("error", out _))
                return root.Clone();
        }
        throw new InvalidOperationException($"No reply among {frames.Length} frame(s) for {method}");
    }

    [Theory]
    [InlineData("sessionKey")]
    [InlineData("sessionManagerId")]
    [InlineData("processId")]
    public async Task MissingStop_IsIdempotentAndNeverConstructsARunspace(string selector)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var reply = await Call("sm.stop", new Dictionary<string, string> { [selector] = "missing" });
            Assert.True(reply.GetProperty("result").GetProperty("stopped").GetBoolean());
            Assert.False(reply.GetProperty("result").GetProperty("found").GetBoolean());
            Assert.Empty(_managers);
            Assert.Empty(_index);
            Assert.Empty(_clients);
        }
    }

    [Fact]
    public async Task Stop_WaitsForTheSameKeyConnectGate()
    {
        var gates = _registry.KeyLocksForTest;
        using var gate = new SemaphoreSlim(0, 1);
        gates["key:pending"] = gate;
        var stop = Call("sm.stop", new { sessionKey = "pending" });
        Assert.False(stop.IsCompleted);
        gate.Release();
        Assert.True((await stop).GetProperty("result").GetProperty("stopped").GetBoolean());
        Assert.Empty(_managers);
    }

    [Fact]
    public async Task Disconnect_OfAManagerThisDaemonDoesNotKnow_IsAnIdempotentSuccess()
    {
        // After a daemon restart the GUI still holds the previous daemon's manager ids, and it
        // unregisters one only when its disconnect succeeds. An error here meant closing that
        // process failed forever and the dead id stayed listed and emitting state.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var reply = await Call("sm.disconnect", new { sessionManagerId = "from-a-previous-daemon" });
            Assert.False(reply.TryGetProperty("error", out _), reply.ToString());
            var result = reply.GetProperty("result");
            Assert.True(result.GetProperty("disconnected").GetBoolean());
            Assert.False(result.GetProperty("found").GetBoolean());
            Assert.Equal(BeagleTerm.SessionServer.SessionServer.InstanceId,
                result.GetProperty("daemonInstanceId").GetString());
        }
    }

    [Fact]
    public async Task Stop_WaitingOnARetiredConnectGate_WaitsForItsReplacement()
    {
        // The re-check sm.connect has (EnterConnectGateAsync): a gate retired and replaced while
        // a stop waited on it is not the key's lock any more. Holding the retired one, the stop
        // ran beside a connect holding the replacement, and its transcript delete could land
        // after the new manager had bound that transcript — every later append silently lost.
        var gates = _registry.KeyLocksForTest;
        var retired = new SemaphoreSlim(0, 1);
        gates["key:raced"] = retired;
        var stop = Call("sm.stop", new { sessionKey = "raced" });
        Assert.False(stop.IsCompleted);

        // Retired and replaced; a connect for the key now holds the replacement.
        var replacement = new SemaphoreSlim(0, 1);
        gates["key:raced"] = replacement;
        retired.Release();

        await Task.Delay(300);
        Assert.False(stop.IsCompleted, "the stop ran under a retired gate beside the current holder");

        replacement.Release();
        var reply = await stop.WaitAsync(TestTimeouts.Hang);
        Assert.True(reply.GetProperty("result").GetProperty("stopped").GetBoolean());
    }

    [Fact]
    public async Task StrictChildStop_ReportsKillFailureWithoutClaimingExit()
    {
        var pty = new RecordingPty { FailKill = true, HasExited = false };
        var model = new ProcessModel { Id = "failed-child", SessionManagerId = "owner", Kind = ProcessKind.Pty,
            Command = "x", Name = "x", StartedAt = DateTime.UtcNow };
        using var child = new ManagedProcess(model, pty, onExited: null);
        await Assert.ThrowsAsync<IOException>(() => child.StopAsync(CancellationToken.None));
        Assert.NotEqual(ProcessModelState.Exited, model.State);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StopByKey_AfterDetachDisposesTheRunspaceAndChildrenButNotAnotherDesktop()
    {
        var a = await Call("sm.connect", new { connectionKind = "local", sessionKey = "desktop-a" });
        var b = await Call("sm.connect", new { connectionKind = "local", sessionKey = "desktop-b" });
        var idA = a.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var idB = b.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var manager = _managers[idA];
        var pty = new RecordingPty();
        var model = new ProcessModel { Id = "child-a", SessionManagerId = idA, Kind = ProcessKind.Pty,
            Command = "x", Name = "x", StartedAt = DateTime.UtcNow };
        Field<ConcurrentDictionary<string, ManagedProcess>>(manager, "_processes")[model.Id] =
            new ManagedProcess(model, pty, onExited: null);
        manager.MarkDisconnected();

        var stopped = await Call("sm.stop", new { sessionKey = "desktop-a", processIds = new[] { "child-a", "desktop-a" } });
        Assert.True(stopped.GetProperty("result").GetProperty("found").GetBoolean());
        Assert.False(stopped.GetProperty("result").TryGetProperty("retained", out _));
        Assert.True(pty.Killed);
        Assert.True(pty.Disposed);
        Assert.False(_managers.ContainsKey(idA));
        Assert.True(_managers.ContainsKey(idB));
        Assert.False(_index.ContainsKey("key:desktop-a"));
        Assert.Equal(idB, _index["key:desktop-b"]);
        Assert.DoesNotContain(_clients.Values, ids => ids.Contains(idA));
        Assert.False((await Call("sm.stop", new { sessionKey = "desktop-a" }))
            .GetProperty("result").GetProperty("found").GetBoolean());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Stop_DoesNotGuessAUriKeyOrStopAForeignHolder()
    {
        var connected = await Call("sm.connect", new { connectionKind = "local" });
        var id = connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var missingKey = (await Call("sm.stop", new { sessionKey = "local://localhost" })).GetProperty("result");
        Assert.False(missingKey.GetProperty("found").GetBoolean());
        Assert.True(missingKey.GetProperty("keylessSessionsPresent").GetBoolean());
        Assert.True(_managers.ContainsKey(id));
        _managers[id].Reattach("another-window");
        Assert.True((await Call("sm.stop", new { sessionManagerId = id })).TryGetProperty("error", out _));
        Assert.True(_managers.ContainsKey(id));
    }

    /// <summary>
    /// An <c>sm.connect</c> that finishes after its client's disconnect cleanup has begun. The
    /// cleanup has already walked that client's managers, so the late one used to be registered
    /// as ATTACHED to a client that no longer exists: never detached, so never swept. It must end
    /// up as an on-time cleanup would have left it — detached and reattachable, not disposed.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task ConnectFinishingAfterItsClientIsGone_LeavesTheManagerDetachedAndReattachable(bool reattachPath)
    {
        const string key = "late-connect";
        if (reattachPath)
        {
            // The reattach branch hands an EXISTING manager to the dead client; same hole.
            var built = await Call("sm.connect", new { connectionKind = "local", sessionKey = key });
            _managers[built.GetProperty("result").GetProperty("sessionManagerId").GetString()!].MarkDisconnected();
        }

        _client.MarkDisconnectCleanupStarted();
        var late = await Call("sm.connect", new { connectionKind = "local", sessionKey = key });
        var id = late.GetProperty("result").GetProperty("sessionManagerId").GetString()!;

        var manager = _managers[id];
        Assert.NotNull(manager.DisconnectedAt);
        Assert.Equal(SessionManagerState.Disconnected, manager.State);
        Assert.Equal(id, _index["key:" + key]);
        Assert.DoesNotContain(_clients.Values, ids => ids.Contains(id));

        // The reconnecting GUI's next connect under the key gets the same manager back.
        using var output = new MemoryStream();
        await using var next = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });
        await _handler.HandleAsync("sm.connect", next, new JsonRpcRequest(2L, "sm.connect",
            JsonSerializer.SerializeToElement(new { connectionKind = "local", sessionKey = key })),
            CancellationToken.None);
        var reply = JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray())).RootElement
            .GetProperty("result");
        Assert.True(reply.GetProperty("reattached").GetBoolean());
        Assert.Equal(id, reply.GetProperty("sessionManagerId").GetString());
        Assert.Null(manager.DisconnectedAt);
    }

    [Theory]
    [InlineData("stop-key")]
    [InlineData("stop-id")]
    [InlineData("stop-child")]
    [InlineData("disconnect")]
    [Trait("Category", "Integration")]
    public async Task RejectedTranscriptDelete_KeepsLiveIdsAndAllowsRetry(string mode)
    {
        const string key = "retryable";
        const string indexKey = "key:" + key;
        var connected = await Call("sm.connect", new { connectionKind = "local", sessionKey = key });
        var id = connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var manager = _managers[id];
        var pty = new RecordingPty();
        var model = new ProcessModel { Id = "retry-child", SessionManagerId = id, Kind = ProcessKind.Pty,
            Command = "x", Name = "x", StartedAt = DateTime.UtcNow };
        var child = new ManagedProcess(model, pty, onExited: null, hasScreen: false);
        Field<ConcurrentDictionary<string, ManagedProcess>>(manager, "_processes")[model.Id] = child;

        using var temp = TestTempDir.Create("sm-stop");
        var root = temp.File("root");
        await using var store = new TranscriptStore(root, queueCapacity: 3);
        store.Begin("console", indexKey, new TranscriptHeader());
        await store.FlushAsync();
        child.BindTranscriptPersistence(store, new TranscriptHeader());
        await store.FlushAsync();
        var handler = new SmRpcHandler(new SessionManagerRegistry(_managers, _clients, _index), store);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.UpdateHeader("console", indexKey, header =>
        {
            entered.Set();
            if (!release.Wait(TestTimeouts.Hang * 2)) throw new TimeoutException();
            return header;
        });
        var method = mode == "disconnect" ? "sm.disconnect" : "sm.stop";
        object selector = mode switch
        {
            "stop-key" => new { sessionKey = key, processIds = new[] { model.Id, key } },
            "stop-child" => new { processId = model.Id },
            _ => new { sessionManagerId = id, processIds = new[] { model.Id, key } }
        };
        try
        {
            Assert.True(entered.Wait(TestTimeouts.Hang));
            store.Append("console", indexKey, "queued");
            store.Append("console", indexKey, "queued-two");
            store.UpdateHeader("console", indexKey, header => { drained.TrySetResult(); return header; });
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Call(method, selector, handler));
            Assert.Contains("control operation was not accepted", error.Message);
            Assert.Same(manager, _managers[id]);
            Assert.Equal(id, _index[indexKey]);
            Assert.Contains(id, _clients[_client.Id]);
            Assert.Equal(0, Field<int>(manager, "_disposed"));
            Assert.True(pty.Killed);
            Assert.False(pty.Disposed);
            Assert.Same(child, manager.GetProcess(model.Id));
            if (mode != "stop-child")
            {
                Assert.True(manager.IsStopping);
                Assert.True(manager.HasLiveWork);
                Assert.Throws<InvalidOperationException>(() => manager.Reattach("another-window"));
                Assert.Equal(_client.Id, manager.ClientId);
                var reattach = await Call("sm.connect", new { connectionKind = "local", sessionKey = key }, handler);
                Assert.True(reattach.TryGetProperty("error", out _));
            }
        }
        finally { release.Set(); }

        await drained.Task.WaitAsync(TestTimeouts.Hang);
        var retry = await Call(method, selector, handler);
        Assert.True(retry.GetProperty("result").GetProperty(mode == "disconnect" ? "disconnected" : "stopped").GetBoolean());
        Assert.True(pty.Killed);
        if (mode != "stop-child")
        {
            Assert.False(_managers.ContainsKey(id));
            Assert.False(_index.ContainsKey(indexKey));
            Assert.DoesNotContain(id, _clients[_client.Id]);
        }
        Assert.Null(await store.LoadAsync(mode == "stop-child" ? "pipes" : "console",
            mode == "stop-child" ? model.Id : indexKey));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CancelledStop_DoesNotPoisonTheManager_AndARetrySucceeds()
    {
        var connected = await Call("sm.connect", new { connectionKind = "local", sessionKey = "cancel-stop" });
        var id = connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var manager = _managers[id];

        // A pipeline on the runspace holds the exec gate, so the stop cannot reach teardown.
        var execGate = Field<SemaphoreSlim>(manager, "_execGate");
        Assert.True(await execGate.WaitAsync(TestTimeouts.Hang));
        try
        {
            using var cts = new CancellationTokenSource();
            var stop = manager.StopAsync(cts.Token);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stop);

            // The caller abandoned the stop; that is not a failed stop, so the manager must not
            // refuse work as "stopping" for the rest of its life.
            Assert.False(manager.IsStopping);
            var reattach = await Call("sm.connect", new { connectionKind = "local", sessionKey = "cancel-stop" });
            Assert.True(reattach.TryGetProperty("result", out _));
        }
        finally { execGate.Release(); }

        // A retry, now that the pipeline is gone, succeeds and forgets the manager.
        var retry = await Call("sm.stop", new { sessionKey = "cancel-stop", processIds = new[] { "cancel-stop" } });
        Assert.True(retry.GetProperty("result").GetProperty("stopped").GetBoolean());
        Assert.False(_managers.ContainsKey(id));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StopHeldByAPipelineThatIgnoresCancel_GivesTheRunspaceUp_AndTheKeyConnectsFresh()
    {
        var connected = await Call("sm.connect", new { connectionKind = "local", sessionKey = "stuck-key-a" });
        var id = connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var manager = _managers[id];
        manager.StopExecGateTimeout = TimeSpan.FromMilliseconds(500);

        // A pipeline that ignores _host.Cancel() keeps the runspace exec gate forever.
        var execGate = Field<SemaphoreSlim>(manager, "_execGate");
        Assert.True(await execGate.WaitAsync(TestTimeouts.Hang));
        try
        {
            // It used to throw "Timed out" here on every attempt, forever: sm.stop could never
            // succeed while the pipeline lived. Past the bound the runspace is now given up.
            var stop = Call("sm.stop", new { sessionKey = "stuck-key-a", processIds = new[] { "stuck-key-a" } });
            var completed = await Task.WhenAny(stop, Task.Delay(TestTimeouts.Hang));
            Assert.True(ReferenceEquals(completed, stop), "sm.stop must answer within the exec-gate bound");
            Assert.True((await stop).GetProperty("result").GetProperty("stopped").GetBoolean());
            Assert.True(manager.RunspaceAbandoned);
            Assert.False(_managers.ContainsKey(id));
            Assert.False(_index.ContainsKey("key:stuck-key-a"));

            // The given-up manager refuses work at once rather than waiting on the stuck gate.
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                manager.ExecuteAsync("1", _ => { }, _ => { }, _ => { }).WaitAsync(TestTimeouts.Hang));
            Assert.Equal(SessionManagerInstance.RunspaceAbandonedMessage, refused.Message);

            // The same key connects to a FRESH runspace while the stuck one still holds its gate.
            var again = await Call("sm.connect", new { connectionKind = "local", sessionKey = "stuck-key-a" });
            var freshId = again.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
            Assert.NotEqual(id, freshId);
            await _managers[freshId].ExecuteAsync("1", _ => { }, _ => { }, _ => { })
                .WaitAsync(TestTimeouts.Hang);
        }
        finally { execGate.Release(); }
    }

    /// <summary>
    /// Only the pipeline's own return dropped its <c>_runningExecutions</c> /
    /// <c>_runningExecutionBySession</c> entries. A stop that gives the runspace up settles the
    /// stuck execution, but its entries stayed for as long as the pipeline never returned — after
    /// the manager they belonged to had been forgotten.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task StopThatGivesUpAStuckPipeline_DropsItsExecutionTracking()
    {
        var connected = await Call("sm.connect", new { connectionKind = "local", sessionKey = "stuck-exec" });
        var id = connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var manager = _managers[id];
        manager.StopExecGateTimeout = TimeSpan.FromMilliseconds(500);

        // Hold the runspace exec gate the way a pipeline that ignores cancel would (PowerShell's
        // stop interrupts even a blocking .NET call, so a real command cannot be made to stick).
        // The execution is accepted and tracked, but can never reach the runspace.
        var execGate = Field<SemaphoreSlim>(manager, "_execGate");
        Assert.True(await execGate.WaitAsync(TestTimeouts.Hang));
        try
        {
            var exec = await Call("sm.exec", new { sessionId = id, command = "1", bashMode = false });
            Assert.False(exec.TryGetProperty("error", out _), exec.ToString());
            var deadline = DateTime.UtcNow + TestTimeouts.Hang;
            while (_handler.TrackedExecutionCount == 0 && DateTime.UtcNow < deadline) await Task.Delay(20);
            Assert.Equal(1, _handler.TrackedExecutionCount);

            var stop = await Call("sm.stop", new { sessionKey = "stuck-exec", processIds = new[] { "stuck-exec" } }).WaitAsync(TestTimeouts.Hang);
            Assert.True(stop.GetProperty("result").GetProperty("stopped").GetBoolean(), stop.ToString());
            Assert.True(manager.RunspaceAbandoned);

            // The pipeline never returned, yet its tracking went with the manager.
            Assert.Equal(0, _handler.TrackedExecutionCount);
        }
        finally { execGate.Release(); }
    }

    private static T Field<T>(object value, string name) =>
        (T)value.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(value)!;

    [Theory]
    [InlineData("stop-child")]
    [InlineData("stop-key")]
    [InlineData("disconnect")]
    [Trait("Category", "Integration")]
    public async Task FailedKill_PreservesHistoryUntilStopAndDeleteSucceed(string mode)
    {
        var connected = await Call("sm.connect", new { connectionKind = "local", sessionKey = "keep-history" });
        var id = connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var manager = _managers[id];
        var pty = new RecordingPty { FailKill = true, HasExited = false };
        var model = new ProcessModel { Id = "history-child", SessionManagerId = id, Kind = ProcessKind.Pty,
            Command = "x", Name = "x", StartedAt = DateTime.UtcNow };
        var child = new ManagedProcess(model, pty, onExited: null, hasScreen: false);
        Field<ConcurrentDictionary<string, ManagedProcess>>(manager, "_processes")[model.Id] = child;
        using var temp = TestTempDir.Create("sm-stop");
        var root = temp.File("root");
        await using var store = new TranscriptStore(root);
        store.Begin("console", "key:keep-history", new TranscriptHeader());
        store.Append("console", "key:keep-history", "console history");
        child.BindTranscriptPersistence(store, new TranscriptHeader());
        store.Append("pipes", model.Id, "chat history");
        var handler = new SmRpcHandler(new SessionManagerRegistry(_managers, _clients, _index), store);
        var method = mode == "disconnect" ? "sm.disconnect" : "sm.stop";
        object selector = mode switch
        {
            "stop-child" => new { processId = model.Id },
            "stop-key" => new { sessionKey = "keep-history", processIds = new[] { model.Id, "keep-history" } },
            _ => new { sessionManagerId = id, processIds = new[] { model.Id, id } }
        };
        await Assert.ThrowsAsync<IOException>(() => Call(method, selector, handler));
        Assert.Equal(new[] { "console history" }, (await store.LoadAsync("console", "key:keep-history"))!.Lines);
        Assert.Equal(new[] { "chat history" }, (await store.LoadAsync("pipes", model.Id))!.Lines);
        Assert.Same(manager, _managers[id]);
        pty.FailKill = false;
        pty.HasExited = true;
        Assert.True((await Call(method, selector, handler)).TryGetProperty("result", out _));
        Assert.Null(await store.LoadAsync("pipes", model.Id));
        if (mode != "stop-child") Assert.Null(await store.LoadAsync("console", "key:keep-history"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [Trait("Category", "Integration")]
    public async Task StopDuringProviderAwait_KillsLateChildWithoutPublishing_AndRetainsFailedCleanup(bool failKill, bool failPid)
    {
        var connected = await Call("sm.connect", new { connectionKind = "local", sessionKey = "spawn-race" });
        var id = connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var manager = _managers[id];
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new TaskCompletionSource<IPtyConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pty = new RecordingPty { FailKill = failKill, HasExited = !failKill, FailPid = failPid };
        var calls = 0;
        manager.SpawnPtyAsync = (_, _) => { calls++; entered.TrySetResult(); return provider.Task; };
        var spawn = manager.SpawnProcessAsync(StubbedProgram, null, 80, 24, null);
        try
        {
            await entered.Task.WaitAsync(TestTimeouts.Hang);
            var stop = Call("sm.stop", new { sessionKey = "spawn-race", allProcesses = true });
            Assert.True(manager.IsStopping);
            Assert.False(stop.IsCompleted);
            var refused = manager.SpawnProcessAsync("must-not-spawn", null, 80, 24, null);
            provider.SetResult(pty);
            await Assert.ThrowsAnyAsync<Exception>(() => spawn);
            if (failKill)
            {
                await Assert.ThrowsAsync<IOException>(() => stop);
                Assert.Same(manager, _managers[id]);
                Assert.Empty(manager.GetAllProcesses());
                pty.FailKill = false;
                pty.HasExited = true;
                stop = Call("sm.stop", new { sessionKey = "spawn-race", allProcesses = true });
            }
            Assert.True((await stop).GetProperty("result").GetProperty("stopped").GetBoolean());
            await Assert.ThrowsAsync<InvalidOperationException>(() => refused);
            Assert.Equal(1, calls);
            Assert.True(pty.Killed);
            Assert.True(pty.Disposed);
            Assert.Empty(manager.GetAllProcesses());
            Assert.False(_managers.ContainsKey(id));
        }
        finally { provider.TrySetResult(pty); }
    }

    /**
     * The old contract rejected the connect when the store could not accept the bind, and a
     * store that STAYED full made the session key unconnectable forever. The current contract:
     * the connect succeeds unpersisted and the gap is named on the timeline — a transcript that
     * cannot be written is "cannot persist", never "cannot connect".
     */
    [Fact]
    [Trait("Category", "Integration")]
    public async Task Connect_SucceedsUnpersisted_WhenTheTranscriptStoreRejects_AndMarksTheGap()
    {
        using var temp = TestTempDir.Create("sm-stop");
        var root = temp.File("root");
        await using var store = new TranscriptStore(root, queueCapacity: 2);
        store.Begin("console", "block-writer", new TranscriptHeader());
        await store.FlushAsync();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        store.UpdateHeader("console", "block-writer", header =>
        {
            entered.Set();
            if (!release.Wait(TestTimeouts.Hang * 2)) throw new TimeoutException();
            return header;
        });
        var handler = new SmRpcHandler(new SessionManagerRegistry(_managers, _clients, _index), store);
        try
        {
            Assert.True(entered.Wait(TestTimeouts.Hang));
            // Fill the queue so the bind's load is rejected (the SaturatedQueue recipe:
            // running op + queued ops).
            store.Append("console", "block-writer", "queued");
            store.UpdateHeader("console", "block-writer", header => header);

            var connected = await Call("sm.connect", new { connectionKind = "local", sessionKey = "persisted" }, handler);
            Assert.False(connected.TryGetProperty("error", out _));
            var id = connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
            Assert.True(_managers.ContainsKey(id));
            Assert.Equal(id, _index["key:persisted"]);
            Assert.Contains(_managers[id].Console.GetHistory(),
                e => e.Kind == HistoryEntryKind.System
                    && JsonSerializer.Serialize(e.Data).Contains("history-unavailable"));
        }
        finally { release.Set(); }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task LegacyFallback_RejectsAnIdThatActuallyNamesAProcessKeyedManager()
    {
        var connected = await Call("sm.connect", new { connectionKind = "local", sessionKey = "current" });
        var id = connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var rejected = await Call("sm.stop", new { sessionManagerId = id, legacyOnly = true });
        Assert.True(rejected.TryGetProperty("error", out _));
        Assert.False(_managers[id].IsStopping);
        Assert.Equal(id, _index["key:current"]);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Disconnect_RefusesAManagerAnotherLiveWindowHolds()
    {
        // sm.disconnect stops and forgets exactly as sm.stop does, and had none of its guard: one
        // window could end another window's runspace by id alone.
        var connected = await Call("sm.connect", new { connectionKind = "local", sessionKey = "held-elsewhere" });
        var id = connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        _managers[id].Reattach("another-window");

        var refused = await Call("sm.disconnect", new { sessionManagerId = id });
        var error = refused.GetProperty("error");
        Assert.Equal(OwnershipGuard.RefusedMessage, error.GetProperty("message").GetString());
        Assert.Equal("another-window", error.GetProperty("data").GetProperty("holderClientId").GetString());
        Assert.True(_managers.ContainsKey(id));
        Assert.False(_managers[id].IsStopping);

        // Detached: nobody holds it, and an abandoned manager must stay stoppable by anyone.
        _managers[id].MarkDisconnected();
        var ok = await Call("sm.disconnect", new { sessionManagerId = id, processIds = new[] { id } });
        Assert.True(ok.GetProperty("result").GetProperty("disconnected").GetBoolean());
        Assert.False(_managers.ContainsKey(id));
    }

    /// <summary>
    /// A manager is rebuilt detached after a live upgrade, and a terminal in it can still be the user's: the window that held it is on
    /// its way back (tests/Statewalk/models/checked/hold-through-upgrade.kdl). An agent does not end it through the manager either.
    /// </summary>
    [Theory]
    [InlineData("sm.disconnect")]
    [InlineData("sm.stop")]
    [Trait("Category", "Integration")]
    public async Task ADetachedManager_WithATerminalKeptForTheWindow_IsNotEndedByAnAgent(string method)
    {
        var connected = await Call("sm.connect", new { connectionKind = "local", sessionKey = "handed-over" });
        var id = connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var manager = _managers[id];
        manager.MarkDisconnected();
        var pty = new RecordingPty();
        var kept = new ManagedProcess(new ProcessModel { Id = "kept", SessionManagerId = id, Kind = ProcessKind.Pty,
            Command = "x", Name = "x", StartedAt = DateTime.UtcNow }, pty, onExited: null, hasScreen: false);
        kept.Pump.KeepForWindow();
        Assert.True(manager.AdoptHandedOver(kept));
        _client.Callers = new CallerDirectory(new ConcurrentDictionary<string, ServerClient> { [_client.Id] = _client });

        var stop = new { sessionManagerId = id, processIds = new[] { "kept", id } };
        var refused = (await Call(method, stop)).GetProperty("error").GetProperty("data");
        Assert.Equal("user-held", refused.GetProperty("reason").GetString());
        Assert.False(pty.Killed);
        Assert.False(manager.IsStopping);

        Assert.True(_client.TryDeclareWindow()); // the user's own window ends it
        Assert.True((await Call(method, stop)).TryGetProperty("result", out _));
        Assert.True(pty.Killed);
    }

    /// <summary>
    /// The window comes back in steps, and an agent's stop can land between any two: its terminal attached while the session is
    /// still held by nobody, or the session claimed by the agent itself. Whoever holds the session, the terminal is the user's.
    /// </summary>
    [Theory]
    [InlineData("sm.disconnect", false, false)]
    [InlineData("sm.disconnect", true, false)]
    [InlineData("sm.disconnect", true, true)]
    [InlineData("sm.stop", false, false)]
    [InlineData("sm.stop", true, false)]
    [InlineData("sm.stop", true, true)]
    [Trait("Category", "Integration")]
    public async Task ATerminalTheWindowHolds_IsNotEndedByAnAgent_WhoeverHoldsItsSession(string method, bool agentHolds, bool windowAttached)
    {
        var connected = await Call("sm.connect", new { connectionKind = "local", sessionKey = "half-back" });
        var id = connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var manager = _managers[id];
        if (!agentHolds) manager.MarkDisconnected();
        var pty = new RecordingPty();
        var users = new ManagedProcess(new ProcessModel { Id = "users", SessionManagerId = id, Kind = ProcessKind.Pty,
            Command = "x", Name = "x", StartedAt = DateTime.UtcNow }, pty, onExited: null, hasScreen: false);
        await using var window = NewClient();
        Assert.True(window.TryDeclareWindow());
        if (agentHolds && !windowAttached) users.Pump.KeepForWindow();
        else Assert.True(users.Pump.TryClaim(window, takeover: null, holdForPaint: false, admit: null, out _));
        Assert.True(manager.AdoptHandedOver(users));
        _client.Callers = new CallerDirectory(new ConcurrentDictionary<string, ServerClient>
        {
            [_client.Id] = _client, [window.Id] = window,
        });

        var refused = (await Call(method, new { sessionManagerId = id, processIds = new[] { "users", id } })).GetProperty("error").GetProperty("data");
        Assert.Equal("user-held", refused.GetProperty("reason").GetString());
        Assert.False(pty.Killed);
        Assert.False(manager.IsStopping);
        Assert.False(manager.ReleaseWhenIdle);
    }

    /// <summary>
    /// A session the window held is kept for it too: an agent neither claims it nor ends its shell, and the window, which connects
    /// before it has said what it is, gets it. After a minute it is anyone's.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task ASessionKeptForTheWindow_IsNotClaimedOrEndedByAnAgent()
    {
        var connect = new { connectionKind = "local", sessionKey = "kept-session" };
        var id = (await Call("sm.connect", connect)).GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var manager = _managers[id];
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        manager.ReturnClock = clock;
        manager.MarkDisconnected();
        manager.KeepForWindow();
        await using var agent = NewClient();
        agent.Callers = new CallerDirectory(new ConcurrentDictionary<string, ServerClient> { [agent.Id] = agent });
        var token = ProcessTokens.Issue("an-agents-terminal");
        try
        {
            async Task Refused(string method, object payload)
            {
                var error = (await CallAs(agent, method, payload)).GetProperty("error").GetProperty("data");
                Assert.Equal("user-held", error.GetProperty("reason").GetString());
                Assert.NotNull(manager.DisconnectedAt);
                Assert.False(manager.IsStopping);
                Assert.False(manager.ReleaseWhenIdle);
            }
            await Refused("sm.connect", new { connectionKind = "local", sessionKey = "kept-session", callerToken = token });
            await Refused("sm.attach", new { sessionManagerId = id, callerToken = token });
            await Refused("sm.stop", new { sessionManagerId = id, processIds = new[] { id } });
            await Refused("sm.disconnect", new { sessionManagerId = id, processIds = new[] { id } });
            await Refused("sm.cancel", new { sessionId = id });
            await Refused("sm.clearOutput", new { sessionId = id, processIds = new[] { id } });

            // The window has the session and has not said yet that it is a window; one of its terminals is still kept for it.
            Assert.Equal(id, (await Call("sm.connect", connect)).GetProperty("result").GetProperty("sessionManagerId").GetString());
            Assert.Equal(_client.Id, manager.GuardedBy);
            Assert.False(_client.IsWindow);
            _client.Callers = agent.Callers = new CallerDirectory(new ConcurrentDictionary<string, ServerClient> { [agent.Id] = agent, [_client.Id] = _client });
            var pty = new RecordingPty();
            var kept = new ManagedProcess(new ProcessModel { Id = "kept", SessionManagerId = id, Kind = ProcessKind.Pty,
                Command = "x", Name = "x", StartedAt = DateTime.UtcNow }, pty, onExited: null, hasScreen: false);
            kept.Pump.KeepForWindow();
            Assert.True(manager.AdoptHandedOver(kept));
            foreach (var force in new[] { null, _client.Id })
            {
                var data = (await CallAs(agent, "sm.stop", new { sessionManagerId = id, processIds = new[] { id, "kept" }, force })).GetProperty("error").GetProperty("data");
                Assert.Equal("user-held", data.GetProperty("reason").GetString());
                Assert.DoesNotContain(_client.Id, data.GetRawText());
            }
            Assert.False(pty.Killed);
            Assert.True((await Call("sm.stop", new { sessionManagerId = id, processIds = new[] { "kept" } })).TryGetProperty("result", out _));
            Assert.True(pty.Killed); // its own close is never refused

            manager.MarkDisconnected();
            Assert.Null(manager.GuardedBy); // detached, like any other
            manager.KeepForWindow();
            clock.Advance(PtyOutputPump.WindowReturnLimit);
            Assert.Null(manager.GuardedBy);
            Assert.True((await CallAs(agent, "sm.stop", new { sessionManagerId = id, processIds = new[] { id } })).TryGetProperty("result", out _));
        }
        finally { ProcessTokens.Revoke("an-agents-terminal"); }
    }

    [Theory]
    [InlineData("sm.disconnect")]
    [InlineData("sm.stop")]
    [Trait("Category", "Integration")]
    public async Task StopAndDisconnect_ForgetThePerManagerState(string method)
    {
        var connected = await Call("sm.connect", new { connectionKind = "local", sessionKey = "forget-me" });
        var id = connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        Assert.Equal(1, _handler.StateCountsForTest.ConnectGates);

        var reply = await Call(method, method == "sm.stop"
            ? new { sessionKey = "forget-me", processIds = new[] { "forget-me" } }
            : (object)new { sessionManagerId = id, processIds = new[] { id } });
        Assert.True(reply.TryGetProperty("result", out _));

        var counts = _handler.StateCountsForTest;
        Assert.Equal(0, counts.ConnectGates);
        Assert.Equal(0, counts.FailedStops);

        // A retired gate is not a broken key: the next connect under it builds a fresh one.
        var again = await Call("sm.connect", new { connectionKind = "local", sessionKey = "forget-me" });
        Assert.True(again.TryGetProperty("result", out _));
    }

    [Fact]
    public async Task KeyLocks_RetireWhenIdleAndUnindexed_AndSurviveWhileHeldOrIndexed()
    {
        // Each of these only grew: a daemon that lived for weeks kept one semaphore for every
        // key it had ever seen. A lock goes when its last lease ends with nothing indexed under
        // the key, and not before.
        using (await _registry.EnterKeyLockAsync("key:idle", CancellationToken.None)) { }
        Assert.False(_registry.KeyLocksForTest.ContainsKey("key:idle"));

        // Indexed: a connect or stop for the key must find the same lock next time.
        _index["key:indexed"] = "m-indexed";
        using (await _registry.EnterKeyLockAsync("key:indexed", CancellationToken.None)) { }
        Assert.True(_registry.KeyLocksForTest.ContainsKey("key:indexed"));

        // Held by someone else: retiring it now would let a second holder run beside the first.
        var first = await _registry.EnterKeyLockAsync("key:held", CancellationToken.None);
        var held = _registry.KeyLocksForTest["key:held"];
        Assert.False(_registry.TryWithKeyLock("key:held", () => { }));
        Assert.Same(held, _registry.KeyLocksForTest["key:held"]);
        first.Dispose();
        Assert.False(_registry.KeyLocksForTest.ContainsKey("key:held"));

        _handler.ForgetSessionState("never-existed");
        Assert.Equal(0, _handler.StateCountsForTest.FailedStops);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task FailedSpawnCleanup_DoesNotPoisonTheManager_AndTheOrphanIsKilledLater()
    {
        var connected = await Call("sm.connect", new { connectionKind = "local", sessionKey = "orphan" });
        var id = connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var manager = _managers[id];

        // The provider started a child, reading its pid failed, and killing it failed too.
        var orphan = new RecordingPty { FailPid = true, FailKill = true, HasExited = false };
        manager.SpawnPtyAsync = (_, _) => Task.FromResult<IPtyConnection>(orphan);
        await Assert.ThrowsAsync<AggregateException>(() => manager.SpawnProcessAsync(StubbedProgram, null, 80, 24, null));

        Assert.False(manager.IsStopping);
        Assert.False(manager.HasLiveWork);
        Assert.Equal(1, manager.OrphanCountForTest);
        // Still usable: a reconnect is not refused as "stopping".
        Assert.True((await Call("sm.connect", new { connectionKind = "local", sessionKey = "orphan" }))
            .TryGetProperty("result", out _));

        // The next spawn retries the kill first.
        orphan.FailKill = false;
        orphan.HasExited = true;
        var healthy = new RecordingPty();
        manager.SpawnPtyAsync = (_, _) => Task.FromResult<IPtyConnection>(healthy);
        var spawned = await manager.SpawnProcessAsync(StubbedProgram, null, 80, 24, null);
        Assert.NotNull(manager.GetProcess(spawned.Model.Id));
        Assert.True(orphan.Killed);
        Assert.True(orphan.Disposed);
        Assert.Equal(0, manager.OrphanCountForTest);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PsVersion_AFallbackIsNotCachedAsAnAnswer()
    {
        var connected = await Call("sm.connect", new { connectionKind = "local", sessionKey = "version" });
        var id = connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var manager = _managers[id];
        var real = manager.CachedPsVersionForTest;
        Assert.NotNull(real);

        // As if the constructor's read had lost to a busy runspace.
        manager.ClearCachedPsVersionForTest();
        var running = manager.ExecuteAsync("Start-Sleep -Seconds 4", _ => { }, _ => { }, _ => { });
        await Task.Delay(300);
        Assert.Equal(SessionManagerInstance.PsVersionFallback, manager.GetEnvironmentInfo().PsVersion);
        Assert.Null(manager.CachedPsVersionForTest);
        await running;

        Assert.Equal(real, manager.GetEnvironmentInfo().PsVersion);
        Assert.Equal(real, manager.CachedPsVersionForTest);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var manager in _managers.Values) manager.Dispose();
        await _client.DisposeAsync();
    }

    /// <summary>
    /// The incident this rule exists for: tmux panes on a "fleet" desktop ran in the session of the
    /// agent pane that split them, beside the user's other agents on another desktop. Shutting the
    /// fleet desktop down stopped that session by key and killed all of them. A stop ends what it
    /// names; the daemon keeps the rest and holds the manager for them.
    /// </summary>
    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("sm.stop")]
    [InlineData("sm.disconnect")]
    public async Task ManagerStop_EndsOnlyTheNamedProcesses_AndKeepsTheManagerForTheRest(string method)
    {
        var connected = await Call("sm.connect", new { connectionKind = "local", sessionKey = "leader" });
        var id = connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var manager = _managers[id];
        var processes = Field<ConcurrentDictionary<string, ManagedProcess>>(manager, "_processes");
        ManagedProcess Child(string childId, RecordingPty pty) => processes[childId] = new ManagedProcess(
            new ProcessModel { Id = childId, SessionManagerId = id, Kind = ProcessKind.Pty,
                Command = "x", Name = childId, StartedAt = DateTime.UtcNow }, pty, onExited: null);
        var panePty = new RecordingPty();
        var agentPty = new RecordingPty();
        Child("fleet-pane", panePty);
        Child("agent-elsewhere", agentPty);

        object selector = method == "sm.stop"
            ? new { sessionKey = "leader", processIds = new[] { "fleet-pane" } }
            : new { sessionManagerId = id, processIds = new[] { "fleet-pane" } };
        var result = (await Call(method, selector)).GetProperty("result");

        Assert.True(result.GetProperty("retained").GetBoolean());
        Assert.Equal("agent-elsewhere", Assert.Single(result.GetProperty("keptProcessIds").EnumerateArray()).GetString());
        Assert.True(panePty.Killed);
        Assert.False(agentPty.Killed);
        Assert.False(agentPty.Disposed);
        Assert.True(_managers.ContainsKey(id));
        // The leader's shell was not named: it is a live tab, kept and not marked for release.
        Assert.True(result.GetProperty("shellKept").GetBoolean());
        Assert.False(manager.ReleaseWhenIdle);

        // A caller that names nothing ends nothing it cannot see — an older client is safe.
        var unnamed = (await Call("sm.stop", new { sessionKey = "leader" })).GetProperty("result");
        Assert.True(unnamed.GetProperty("retained").GetBoolean());
        Assert.False(agentPty.Killed);

        // The owner of everything (a backend reset) says so and gets the whole manager.
        var all = (await Call("sm.stop", new { sessionKey = "leader", allProcesses = true })).GetProperty("result");
        Assert.False(all.TryGetProperty("retained", out _));
        Assert.True(agentPty.Killed);
        Assert.False(_managers.ContainsKey(id));
    }

    /// <summary>
    /// The named are stopped one after another, and one may end with another before its turn (<c>--end-with-parent</c>):
    /// it was closed too.
    /// </summary>
    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("sm.stop", false)]
    [InlineData("sm.disconnect", false)]
    [InlineData("sm.stop", true)]
    public async Task ManagerStop_CountsAllItNamesAsClosed_FromTheFirstOneOn(string method, bool fails)
    {
        var connected = await Call("sm.connect", new { connectionKind = "local", sessionKey = "leader" });
        var id = connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var seen = new List<bool>();
        ManagedProcess one = null!, two = null!, kept = null!, elsewhere = null!;
        RecordingPty Pty() => new()
        {
            FailKill = fails, HasExited = !fails,
            OnKill = () => seen.AddRange([one.Closed, two.Closed, kept.Closed, elsewhere.Closed]),
        };
        one = AddChild(_managers[id], "one", Pty());
        two = AddChild(_managers[id], "two", Pty());
        kept = AddChild(_managers[id], "kept", new RecordingPty());
        // This stop doesn't end what another session holds, whatever it names.
        var other = (await Call("sm.connect", new { connectionKind = "local", sessionKey = "other" }))
            .GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        elsewhere = AddChild(_managers[other], "elsewhere", new RecordingPty());
        Assert.False(one.Closed || two.Closed);

        string[] named = ["one", "two", "elsewhere"];
        Task<JsonElement> StopAsync() => Call(method, method == "sm.stop"
            ? new { sessionKey = "leader", processIds = named }
            : new { sessionManagerId = id, processIds = named });

        if (fails) await Assert.ThrowsAsync<IOException>(StopAsync);
        else Assert.False((await StopAsync()).TryGetProperty("error", out _));
        Assert.Equal([true, true, false, false], seen.Take(4));
        // A stop that failed closed nothing: they run on, and may end by themselves later.
        Assert.Equal((!fails, !fails, false), (one.Closed, two.Closed, kept.Closed));
    }

    private ManagedProcess AddChild(SessionManagerInstance manager, string childId, RecordingPty pty,
        bool exited = false, bool pipes = false)
    {
        var model = new ProcessModel { Id = childId, SessionManagerId = manager.Id, Kind = ProcessKind.Pty,
            Command = "x", Name = childId, StartedAt = DateTime.UtcNow };
        if (exited) model.State = ProcessModelState.Exited;
        return Field<ConcurrentDictionary<string, ManagedProcess>>(manager, "_processes")[childId] =
            new ManagedProcess(model, pty, onExited: null, hasScreen: !pipes);
    }

    /// <summary>
    /// Desktop B shows only a pane riding desktop A's PowerShell tab session P. Shutting B down
    /// names B's pane. P's shell — its runspace, history, commands — is A's tab: kept, and not
    /// marked for release (it is a live tab, not one awaiting its end).
    /// </summary>
    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("sm.stop")]
    [InlineData("sm.disconnect")]
    public async Task KeyedShell_IsKeptUnlessNamed_AndIsNotMarkedForRelease(string method)
    {
        var connected = await Call("sm.connect", new { connectionKind = "local", sessionKey = "tab-p" });
        var id = connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var manager = _managers[id];
        var panePty = new RecordingPty(); // confirms its exit when stopped
        var pane = AddChild(manager, "pane-on-b", panePty);

        object NameOnly(params string[] ids) => method == "sm.stop"
            ? new { sessionKey = "tab-p", processIds = ids }
            : new { sessionManagerId = id, processIds = ids };
        var result = (await Call(method, NameOnly("pane-on-b"))).GetProperty("result");

        Assert.True(result.GetProperty("retained").GetBoolean());
        Assert.True(result.GetProperty("shellKept").GetBoolean());
        Assert.Empty(result.GetProperty("keptProcessIds").EnumerateArray());
        Assert.True(panePty.Killed);
        Assert.Same(manager, _managers[id]);
        Assert.False(manager.IsStopping);
        Assert.False(manager.ReleaseWhenIdle);
        pane.Model.State = ProcessModelState.Exited; // what its exit event records

        // Nothing named at all: still nothing ended.
        Assert.True((await Call(method, NameOnly())).GetProperty("result").GetProperty("shellKept").GetBoolean());
        Assert.Same(manager, _managers[id]);

        // Named by its session key (sm.stop) or its id (sm.disconnect): the shell ends.
        var ended = (await Call(method, NameOnly(method == "sm.stop" ? "tab-p" : id))).GetProperty("result");
        Assert.False(ended.TryGetProperty("retained", out _));
        Assert.False(_managers.ContainsKey(id));
    }

    /// <summary>A keyless shell running a command has work in it: kept unless named.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task KeylessShell_RunningACommand_IsKeptUnlessNamed()
    {
        var connected = await Call("sm.connect", new { connectionKind = "local" });
        var id = connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var manager = _managers[id];
        var execGate = Field<SemaphoreSlim>(manager, "_execGate");
        Assert.True(await execGate.WaitAsync(TestTimeouts.Hang));
        try
        {
            var result = (await Call("sm.disconnect", new { sessionManagerId = id })).GetProperty("result");
            Assert.True(result.GetProperty("shellKept").GetBoolean());
            Assert.False(manager.IsStopping);
            Assert.False(manager.ReleaseWhenIdle);
        }
        finally { execGate.Release(); }
        // Idle and keyless, it is nobody's tab: a nameless stop may end it (the old contract).
        Assert.False((await Call("sm.disconnect", new { sessionManagerId = id }))
            .GetProperty("result").TryGetProperty("retained", out _));
        Assert.False(_managers.ContainsKey(id));
    }

    /// <summary>
    /// The shell was named while terminals other desktops show still ran in it: marked for release.
    /// A reattach claims the manager again, which clears the mark, and the sweep must then never
    /// dispose it — not once its last kept process exits, nor ever while it is somebody's.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task ReleaseMark_IsClearedByAReattach_AndTheSweepNeverDisposesTheReclaimedManager()
    {
        await using var server = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        var handler = new SmRpcHandler(server.ManagerRegistryForTest);
        var managers = server.ManagerRegistryForTest.Managers;

        var connected = await Call("sm.connect", new { connectionKind = "local", sessionKey = "leader-tab" }, handler);
        var id = connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var manager = managers[id];
        var agentPty = new RecordingPty { HasExited = false };
        var agent = AddChild(manager, "agent", agentPty);

        var stopped = (await Call("sm.stop", new { sessionKey = "leader-tab", processIds = new[] { "leader-tab" } }, handler))
            .GetProperty("result");
        Assert.True(stopped.GetProperty("retained").GetBoolean());
        Assert.False(stopped.GetProperty("shellKept").GetBoolean());
        Assert.True(manager.ReleaseWhenIdle);
        Assert.False(agentPty.Killed);

        // The kept process is still live: the sweep leaves a marked manager alone.
        server.SweepAbandonedSessionManagers();
        Assert.Same(manager, managers[id]);

        // Somebody claims it again (a pane's restore reconnects under the leader's key).
        var again = (await Call("sm.connect", new { connectionKind = "local", sessionKey = "leader-tab" }, handler))
            .GetProperty("result");
        Assert.True(again.GetProperty("reattached").GetBoolean());
        Assert.False(manager.ReleaseWhenIdle);

        agent.Model.State = ProcessModelState.Exited;
        server.SweepAbandonedSessionManagers();
        Assert.Same(manager, managers[id]);
        Assert.False(agentPty.Killed);

        // Control: marked and unclaimed, the sweep DOES release it once nothing live is left.
        agent.Model.State = ProcessModelState.Running;
        await Call("sm.stop", new { sessionKey = "leader-tab", processIds = new[] { "leader-tab" } }, handler);
        Assert.True(manager.ReleaseWhenIdle);
        agent.Model.State = ProcessModelState.Exited;
        server.SweepAbandonedSessionManagers();
        Assert.False(managers.ContainsKey(id));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ReleaseMark_IsClearedByAnAdoption()
    {
        var connected = await Call("sm.connect", new { connectionKind = "local", sessionKey = "adopt-me" });
        var id = connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var manager = _managers[id];
        AddChild(manager, "kept", new RecordingPty { HasExited = false });
        await Call("sm.stop", new { sessionKey = "adopt-me", processIds = new[] { "adopt-me" } });
        Assert.True(manager.ReleaseWhenIdle);

        manager.MarkDisconnected();
        var adopted = await Call("sm.attach", new { sessionManagerId = id });
        Assert.True(adopted.TryGetProperty("result", out _), adopted.ToString());
        Assert.False(manager.ReleaseWhenIdle);
    }

    /// <summary>A split racing a shutdown: the spawn in flight is live and unnamed, so it is kept.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task SpawnInFlight_IsKept_AndPublishesIntoTheRetainedManager()
    {
        var connected = await Call("sm.connect", new { connectionKind = "local" });
        var id = connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var manager = _managers[id];
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new TaskCompletionSource<IPtyConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pty = new RecordingPty { HasExited = false };
        manager.SpawnPtyAsync = (_, _) => { entered.TrySetResult(); return provider.Task; };
        var spawn = manager.SpawnProcessAsync(StubbedProgram, null, 80, 24, null);
        try
        {
            await entered.Task.WaitAsync(TestTimeouts.Hang);
            var result = (await Call("sm.disconnect", new { sessionManagerId = id, processIds = new[] { id } }))
                .GetProperty("result");
            Assert.True(result.GetProperty("retained").GetBoolean());
            Assert.False(manager.IsStopping);
            Assert.True(manager.ReleaseWhenIdle);
            provider.SetResult(pty);
            var published = await spawn.WaitAsync(TestTimeouts.Hang);
            Assert.Same(published, manager.GetProcess(published.Model.Id));
            Assert.False(pty.Killed);
        }
        finally { provider.TrySetResult(pty); }
    }

    /// <summary>
    /// <c>sm.stop {sessionKey}</c> with no live manager: the key's console history is the shell's
    /// record and goes only when the caller named that shell.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task NoManagerKeyStop_KeepsTheHistoryUnlessTheShellIsNamed()
    {
        using var temp = TestTempDir.Create("sm-stop");
        var root = temp.File("root");
        await using var store = new TranscriptStore(root);
        store.Begin("console", "key:cold-tab", new TranscriptHeader());
        store.Append("console", "key:cold-tab", "history");
        await store.FlushAsync();
        var handler = new SmRpcHandler(new SessionManagerRegistry(_managers, _clients, _index), store);

        var unnamed = (await Call("sm.stop", new { sessionKey = "cold-tab", processIds = new[] { "some-pane" } }, handler))
            .GetProperty("result");
        Assert.False(unnamed.GetProperty("found").GetBoolean());
        await store.FlushAsync();
        Assert.Equal(new[] { "history" }, (await store.LoadAsync("console", "key:cold-tab"))!.Lines);

        await Call("sm.stop", new { sessionKey = "cold-tab", processIds = new[] { "cold-tab" } }, handler);
        await store.FlushAsync();
        Assert.Null(await store.LoadAsync("console", "key:cold-tab"));
    }

    /// <summary>A whole-manager stop deletes the transcripts of exited processes it named, never others.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task WholeStop_DeletesOnlyTheNamedExitedTranscripts()
    {
        using var temp = TestTempDir.Create("sm-stop");
        var root = temp.File("root");
        await using var store = new TranscriptStore(root);
        var handler = new SmRpcHandler(new SessionManagerRegistry(_managers, _clients, _index), store);
        var connected = await Call("sm.connect", new { connectionKind = "local", sessionKey = "tx-tab" }, handler);
        var id = connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
        var manager = _managers[id];
        foreach (var childId in new[] { "named-chat", "other-chat" })
        {
            var child = AddChild(manager, childId, new RecordingPty(), exited: true, pipes: true);
            child.BindTranscriptPersistence(store, new TranscriptHeader());
            store.Append("pipes", childId, "chat");
        }
        await store.FlushAsync();

        var result = (await Call("sm.stop", new { sessionKey = "tx-tab", processIds = new[] { "tx-tab", "named-chat" } }, handler))
            .GetProperty("result");
        Assert.False(result.TryGetProperty("retained", out _));
        Assert.False(_managers.ContainsKey(id));
        await store.FlushAsync();
        Assert.Null(await store.LoadAsync("pipes", "named-chat"));
        Assert.Equal(new[] { "chat" }, (await store.LoadAsync("pipes", "other-chat"))!.Lines);
    }

    private sealed class RecordingPty : IPtyConnection
    {
        public bool Killed { get; private set; }
        public bool Disposed { get; private set; }
        public bool FailKill { get; set; }
        public bool HasExited { get; set; } = true;
        public bool FailPid { get; init; }
        public Action? OnKill { get; init; }
        public Stream ReaderStream { get; } = new MemoryStream();
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => FailPid ? throw new InvalidOperationException("Cannot read provider pid") : 4242;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => HasExited;
        public void Kill()
        {
            OnKill?.Invoke();
            if (FailKill) throw new IOException("Kill failed");
            Killed = true;
        }
        public void Resize(int cols, int rows) { }
        public void Dispose() => Disposed = true;
    }
}
