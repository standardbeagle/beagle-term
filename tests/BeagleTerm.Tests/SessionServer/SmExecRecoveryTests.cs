using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Every <c>sm.exec</c> the daemon accepts must end in exactly one <c>sm.complete</c> delivered to
/// the client that is waiting for it, and every stuck execution must be recoverable by the user
/// with <c>sm.cancel</c>. A pane that sits at "Running..." forever is the failure all of these
/// guard against, from a different direction each.
///
/// Driven at the handler with real runspaces (Integration: <c>tman testf</c> with this class's
/// name), over wire captures that wait for one specific frame rather than reading "the next line".
/// </summary>
[Collection("IntegrationServer")]
[Trait("Category", "Integration")]
public sealed class SmExecRecoveryTests : IAsyncLifetime
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private readonly ConcurrentDictionary<string, SessionManagerInstance> _managers = new();
    private readonly ConcurrentDictionary<string, HashSet<string>> _clients = new();
    private readonly ConcurrentDictionary<string, string> _index = new();
    private readonly SmRpcHandler _handler;
    private readonly List<ServerClient> _open = [];
    private long _nextId;

    public SmExecRecoveryTests()
    {
        _handler = new SmRpcHandler(new SessionManagerRegistry(_managers, _clients, _index));
    }

    private (ServerClient Client, WireCapture Wire) NewClient()
    {
        var pair = WireCapture.NewClient();
        _open.Add(pair.Client);
        return pair;
    }

    private async Task<JsonElement> Call(ServerClient client, WireCapture wire, string method, object payload)
    {
        var id = Interlocked.Increment(ref _nextId);
        await _handler.HandleAsync(method, client,
                new JsonRpcRequest(id, method, JsonSerializer.SerializeToElement(payload)), CancellationToken.None)
            .WaitAsync(Bound);
        return await wire.ReplyAsync(id, Bound);
    }

    private async Task<string> ConnectAsync(ServerClient client, WireCapture wire, string key)
    {
        var connected = await Call(client, wire, "sm.connect", new { connectionKind = "local", sessionKey = key });
        return connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
    }

    private async Task<string> ExecAsync(ServerClient client, WireCapture wire, object payload)
    {
        var reply = await Call(client, wire, "sm.exec", payload);
        Assert.True(reply.TryGetProperty("result", out var result), $"sm.exec refused: {reply}");
        return result.GetProperty("executionId").GetString()!;
    }

    // --- An exec the daemon accepts reaches the client that sent it ---

    [Fact]
    public async Task Exec_OnADetachedManager_DeliversItsOutputAndCompletionToTheCaller()
    {
        var (gone, goneWire) = NewClient();
        var id = await ConnectAsync(gone, goneWire, "exec-detached");
        _managers[id].MarkDisconnectedIf(gone.Id); // its window went away

        var (caller, wire) = NewClient();
        var executionId = await ExecAsync(caller, wire,
            new { sessionId = id, command = "Write-Output 'from-detached'", bashMode = false });

        var complete = await wire.NotificationAsync("sm.complete", executionId, Bound);
        Assert.Equal(0, complete.GetProperty("exitCode").GetInt32());
        Assert.Contains(wire.Notifications("sm.output").Concat(wire.Notifications("sm.object")),
            n => n.GetProperty("executionId").GetString() == executionId);
        // It is the caller's now: a later disconnect of the caller is what detaches it.
        Assert.True(_managers[id].IsOwnedBy(caller.Id));
        Assert.Null(_managers[id].DisconnectedAt);
    }

    [Fact]
    public async Task ForcedExec_OnAnotherWindowsManager_DeliversToTheForcingWindow()
    {
        var (holder, holderWire) = NewClient();
        var id = await ConnectAsync(holder, holderWire, "exec-forced");

        var (caller, wire) = NewClient();
        var executionId = await ExecAsync(caller, wire,
            new { sessionId = id, command = "1", bashMode = false, force = holder.Id });

        var complete = await wire.NotificationAsync("sm.complete", executionId, Bound);
        Assert.Equal(0, complete.GetProperty("exitCode").GetInt32());
        Assert.DoesNotContain(holderWire.Notifications("sm.complete"),
            n => n.GetProperty("executionId").GetString() == executionId);
    }

    [Fact]
    public async Task DefaultManager_BuiltAfterItsClientsCleanupBegan_IsNotLeaked()
    {
        var (client, wire) = NewClient();
        client.MarkDisconnectCleanupStarted();

        var reply = await Call(client, wire, "sm.exec", new { command = "1", bashMode = false });

        Assert.True(reply.TryGetProperty("error", out _));
        Assert.False(_managers.ContainsKey(client.Id), "a default manager outlived its client's cleanup");
        Assert.False(_clients.ContainsKey(client.Id));
    }

    // --- sm.cancel always gives a definite outcome ---

    [Fact]
    public async Task CancelQueued_SettlesItAtOnce_AndTakesItOutOfTheQueue()
    {
        var (client, wire) = NewClient();
        var id = await ConnectAsync(client, wire, "cancel-queued");
        var running = await ExecAsync(client, wire,
            new { sessionId = id, command = "Start-Sleep -Seconds 30", bashMode = false });
        // Taken off the queue first: until the drain loop has dequeued it, it too is "waiting",
        // and the Waiting == 0 below read 1 under load.
        await WaitUntilRunningAsync(id);
        var queued = await ExecAsync(client, wire,
            new { sessionId = id, command = "Write-Output 'must-not-run'", bashMode = false });

        var reply = (await Call(client, wire, "sm.cancel", new { sessionId = id, executionId = queued }))
            .GetProperty("result");
        Assert.True(reply.GetProperty("cancelled").GetBoolean());
        Assert.Equal("queued", reply.GetProperty("state").GetString());

        // Settled now — not when the 30s command ahead of it ends: the command ahead must still be
        // running when the queued one's completion arrives (the hang bound only stops a hang).
        var complete = await wire.NotificationAsync("sm.complete", queued, TestTimeouts.Hang);
        Assert.DoesNotContain(wire.Notifications("sm.complete"),
            n => n.TryGetProperty("executionId", out var e) && e.GetString() == running);
        Assert.Equal(-1, complete.GetProperty("exitCode").GetInt32());
        Assert.True(complete.GetProperty("cancelled").GetBoolean());
        Assert.Equal(0, _managers[id].ExecQueue.Waiting);

        // Clean up the running one; it settles as cancelled.
        await Call(client, wire, "sm.cancel", new { sessionId = id, executionId = running });
        var first = await wire.NotificationAsync("sm.complete", running, Bound);
        Assert.True(first.GetProperty("cancelled").GetBoolean());
        Assert.DoesNotContain(wire.Notifications("sm.output"),
            n => n.GetProperty("executionId").GetString() == queued);
    }

    [Fact]
    public async Task CancelRunning_ThatStops_CompletesAsCancelled()
    {
        var (client, wire) = NewClient();
        var id = await ConnectAsync(client, wire, "cancel-running");
        var executionId = await ExecAsync(client, wire,
            new { sessionId = id, command = "Start-Sleep -Seconds 30", bashMode = false });
        await WaitUntilRunningAsync(id);

        var reply = (await Call(client, wire, "sm.cancel", new { sessionId = id, executionId }))
            .GetProperty("result");
        Assert.Equal("running", reply.GetProperty("state").GetString());

        var complete = await wire.NotificationAsync("sm.complete", executionId, Bound);
        Assert.Equal(-1, complete.GetProperty("exitCode").GetInt32());
        Assert.True(complete.GetProperty("cancelled").GetBoolean());
        Assert.False(complete.GetProperty("abandoned").GetBoolean());
    }

    /// <summary>
    /// A blocking .NET call cannot be stopped by PowerShell: <c>Stop()</c> waits for it. The client
    /// still gets a terminal answer after the grace, told why the session stays busy — and when the
    /// call finally returns, no second completion and the session is usable again.
    /// </summary>
    [Fact]
    public async Task CancelRunning_ThatWillNotStop_IsReportedAbandoned_OnceOnly()
    {
        _handler.CancelGrace = TimeSpan.FromMilliseconds(300);
        var (client, wire) = NewClient();
        var id = await ConnectAsync(client, wire, "cancel-abandoned");
        var stuck = await ExecAsync(client, wire,
            new { sessionId = id, command = "[System.Threading.Thread]::Sleep(12000)", bashMode = false });
        await WaitUntilRunningAsync(id);

        await Call(client, wire, "sm.cancel", new { sessionId = id, executionId = stuck });

        var complete = await wire.NotificationAsync("sm.complete", stuck, TestTimeouts.Hang);
        Assert.True(complete.GetProperty("abandoned").GetBoolean(),
            "the completion came from the command ending, not from the cancel's backstop");
        var error = await wire.NotificationAsync("sm.error", stuck, Bound);
        Assert.Equal(SmRpcHandler.AbandonedMessage, error.GetProperty("error").GetString());

        // Asking again reports the settled outcome, not "running".
        var again = (await Call(client, wire, "sm.cancel", new { sessionId = id, executionId = stuck }))
            .GetProperty("result");
        Assert.Equal("completed", again.GetProperty("state").GetString());

        // The session comes back once the call returns, and the stuck one never completes twice.
        var next = await ExecAsync(client, wire, new { sessionId = id, command = "1", bashMode = false });
        var nextComplete = await wire.NotificationAsync("sm.complete", next, Bound);
        Assert.Equal(0, nextComplete.GetProperty("exitCode").GetInt32());
        Assert.Single(wire.Notifications("sm.complete"), n => n.GetProperty("executionId").GetString() == stuck);
    }

    /// <summary>
    /// The abandoned message tells the user to stop the session — and stopping it used to fail
    /// forever: StopAsync waited a bounded time for the exec gate, threw, and never escalated, so
    /// sm.stop, desktop:shutdown and every command queued behind the stuck one stayed stuck. The
    /// stop now gives the runspace up: it answers, the queued command fails with a reason, and the
    /// next connect under the same key gets a fresh, working runspace.
    /// </summary>
    [Fact]
    public async Task Stop_AfterACommandThatWillNotStop_GivesTheRunspaceUp_AndTheKeyGetsAFreshOne()
    {
        _handler.CancelGrace = TimeSpan.FromMilliseconds(300);
        var (client, wire) = NewClient();
        var id = await ConnectAsync(client, wire, "stop-abandoned");
        _managers[id].StopExecGateTimeout = TimeSpan.FromSeconds(1);
        // Uninterruptible by PowerShell's Stop; finite so the leaked thread ends after the test.
        var stuck = await ExecAsync(client, wire,
            new { sessionId = id, command = "[System.Threading.Thread]::Sleep(20000)", bashMode = false });
        await WaitUntilRunningAsync(id);
        var queued = await ExecAsync(client, wire,
            new { sessionId = id, command = "Write-Output 'must-not-run'", bashMode = false });

        await Call(client, wire, "sm.cancel", new { sessionId = id, executionId = stuck });
        var abandoned = await wire.NotificationAsync("sm.complete", stuck, Bound);
        Assert.True(abandoned.GetProperty("abandoned").GetBoolean());

        // Bounded by Call: the stop answers instead of failing "Timed out" forever.
        var stopped = await Call(client, wire, "sm.stop", new { sessionManagerId = id, processIds = new[] { id } });
        Assert.True(stopped.GetProperty("result").GetProperty("stopped").GetBoolean(), stopped.ToString());
        Assert.False(_managers.ContainsKey(id));
        Assert.False(_index.ContainsKey("key:stop-abandoned"));

        // The command queued behind the stuck one is failed with a reason, not left waiting.
        var queuedComplete = await wire.NotificationAsync("sm.complete", queued, Bound);
        Assert.Equal(1, queuedComplete.GetProperty("exitCode").GetInt32());
        var queuedError = await wire.NotificationAsync("sm.error", queued, Bound);
        Assert.Equal(SessionManagerInstance.RunspaceAbandonedMessage, queuedError.GetProperty("error").GetString());
        Assert.DoesNotContain(wire.Notifications("sm.output"),
            n => n.GetProperty("executionId").GetString() == queued);
        Assert.Single(wire.Notifications("sm.complete"), n => n.GetProperty("executionId").GetString() == stuck);

        // Same key, fresh runspace, and it works.
        var freshId = await ConnectAsync(client, wire, "stop-abandoned");
        Assert.NotEqual(id, freshId);
        var next = await ExecAsync(client, wire,
            new { sessionId = freshId, command = "Write-Output 'fresh'", bashMode = false });
        var nextComplete = await wire.NotificationAsync("sm.complete", next, Bound);
        Assert.Equal(0, nextComplete.GetProperty("exitCode").GetInt32());
    }

    /// <summary>
    /// sm.stop with no prior sm.cancel: the stuck execution itself must still get its one terminal
    /// report, or its pane sits at "Running..." after the session is gone.
    /// </summary>
    [Fact]
    public async Task Stop_WithoutACancel_SettlesTheStuckExecution()
    {
        var (client, wire) = NewClient();
        var id = await ConnectAsync(client, wire, "stop-uncancelled");
        _managers[id].StopExecGateTimeout = TimeSpan.FromSeconds(1);
        var stuck = await ExecAsync(client, wire,
            new { sessionId = id, command = "[System.Threading.Thread]::Sleep(20000)", bashMode = false });
        await WaitUntilRunningAsync(id);

        var stopped = await Call(client, wire, "sm.stop", new { sessionManagerId = id, processIds = new[] { id } });
        Assert.True(stopped.GetProperty("result").GetProperty("stopped").GetBoolean(), stopped.ToString());

        var complete = await wire.NotificationAsync("sm.complete", stuck, Bound);
        Assert.True(complete.GetProperty("abandoned").GetBoolean());
        var error = await wire.NotificationAsync("sm.error", stuck, Bound);
        Assert.Equal(SmRpcHandler.StoppedWhileStuckMessage, error.GetProperty("error").GetString());
    }

    /// <summary>
    /// The ordinary stop — the running command honours the cancel — must complete it AND every
    /// command queued behind it. Only the given-up-runspace path failed the queue up front; on this
    /// one the queued commands ran into the stopping manager after <c>sm.stop</c> had disposed it,
    /// and their <c>sm.complete</c> was dropped by the disposed manager (and the running command's
    /// raced the dispose the same way): panes left at "Running..." with no session behind them.
    /// </summary>
    [Fact]
    public async Task Stop_WhileACommandRuns_CompletesItAndEveryCommandQueuedBehindIt()
    {
        var (client, wire) = NewClient();
        var id = await ConnectAsync(client, wire, "stop-queued");
        var running = await ExecAsync(client, wire,
            new { sessionId = id, command = "Start-Sleep -Seconds 30", bashMode = false });
        await WaitUntilRunningAsync(id);
        var queued = new[]
        {
            await ExecAsync(client, wire, new { sessionId = id, command = "Write-Output 'never-1'", bashMode = false }),
            await ExecAsync(client, wire, new { sessionId = id, command = "Write-Output 'never-2'", bashMode = false }),
        };

        var stopped = await Call(client, wire, "sm.stop", new { sessionManagerId = id, processIds = new[] { id } });
        Assert.True(stopped.GetProperty("result").GetProperty("stopped").GetBoolean(), stopped.ToString());
        Assert.False(_managers.ContainsKey(id));

        var runningComplete = await wire.NotificationAsync("sm.complete", running, TestTimeouts.Hang);
        Assert.True(runningComplete.GetProperty("cancelled").GetBoolean());
        foreach (var executionId in queued)
        {
            var complete = await wire.NotificationAsync("sm.complete", executionId, TestTimeouts.Hang);
            Assert.NotEqual(0, complete.GetProperty("exitCode").GetInt32());
            Assert.DoesNotContain(wire.Notifications("sm.output").Concat(wire.Notifications("sm.object")),
                n => n.GetProperty("executionId").GetString() == executionId);
        }
    }

    // --- A command its own prompt ended, whose cleanup is slow or hangs ---

    /// <summary>Runs a command that asks, then cleans up in a <c>finally</c> held at a gate; the prompt is cancelled
    /// and the command is inside its <c>finally</c> when this returns.</summary>
    private async Task<string> CancelAtThePromptAsync(ServerClient client, WireCapture wire, string id, HeldCleanup cleanup)
    {
        var executionId = await ExecAsync(client, wire, new
        {
            sessionId = id, bashMode = false, prompts = true,
            command = $"try {{ Read-Host 'name' }} finally {{ [{typeof(HeldCleanup).FullName}]::Wait('{cleanup.Key}'); Write-Output 'cleaned up' }}",
        });
        var opened = await wire.NotificationAsync("sm.promptOpened", executionId, Bound);
        var answered = await Call(client, wire, "sm.promptAnswer",
            new { sessionId = id, promptId = opened.GetProperty("prompt").GetProperty("promptId").GetString(), cancel = true });
        Assert.True(answered.TryGetProperty("result", out _), answered.ToString());
        await cleanup.Entered.WaitAsync(Bound);
        return executionId;
    }

    /// <summary>
    /// The prompt's own stop had no backstop: with a <c>finally</c> that never ends, the block stayed at "Running..."
    /// although the user had cancelled at the prompt.
    /// </summary>
    [Fact]
    public async Task CancelledAtThePrompt_WithACleanupThatHangs_IsReportedAfterTheGrace_WithThePromptsReason()
    {
        _handler.CancelGrace = TimeSpan.FromMilliseconds(300);
        using var cleanup = new HeldCleanup();
        var (client, wire) = NewClient();
        var id = await ConnectAsync(client, wire, "prompt-hangs");
        var executionId = await CancelAtThePromptAsync(client, wire, id, cleanup);

        var complete = await wire.NotificationAsync("sm.complete", executionId, Bound);
        Assert.True(complete.GetProperty("cancelled").GetBoolean());
        Assert.True(complete.GetProperty("abandoned").GetBoolean());
        var error = await wire.NotificationAsync("sm.error", executionId, Bound);
        Assert.StartsWith(ConsolePromptBroker.CancelledMessage, error.GetProperty("error").GetString());
    }

    /// <summary>The grace is for reporting only: a slow <c>finally</c> that ends within it runs to its end.</summary>
    [Fact]
    public async Task CancelledAtThePrompt_WithASlowCleanup_RunsItToItsEnd_AndIsNotAbandoned()
    {
        _handler.CancelGrace = TimeSpan.FromMinutes(10);
        using var cleanup = new HeldCleanup();
        var (client, wire) = NewClient();
        var id = await ConnectAsync(client, wire, "prompt-slow-cleanup");
        var executionId = await CancelAtThePromptAsync(client, wire, id, cleanup);
        Assert.DoesNotContain(wire.Notifications("sm.complete"), n => n.GetProperty("executionId").GetString() == executionId);

        cleanup.Release();

        var complete = await wire.NotificationAsync("sm.complete", executionId, Bound);
        Assert.True(cleanup.Finished, "the cleanup did not run past the gate");
        Assert.True(complete.GetProperty("cancelled").GetBoolean());
        Assert.False(complete.GetProperty("abandoned").GetBoolean());
        var error = await wire.NotificationAsync("sm.error", executionId, Bound);
        Assert.Equal(ConsolePromptBroker.CancelledMessage, error.GetProperty("error").GetString());
    }

    /// <summary>
    /// The cleanup ends as the bound does: the command is over and its own report is on its way (held here at the
    /// repository read it makes first) when the bound's report is made. That one said "has not ended yet".
    /// </summary>
    [Fact]
    public async Task CancelledAtThePrompt_WithACleanupThatEndsAtTheBound_IsNotReportedAsStillRunning()
    {
        _handler.CancelGrace = TimeSpan.FromMinutes(10); // the bound is called by hand below
        using var cleanup = new HeldCleanup();
        var (client, wire) = NewClient();
        var id = await ConnectAsync(client, wire, "prompt-ends-at-the-bound");
        var executionId = await CancelAtThePromptAsync(client, wire, id, cleanup);
        var record = _handler.ExecutionOf(executionId)!;
        using var ownReport = new HeldRepoRead();
        _handler.Repos = ownReport.Cache;

        cleanup.Release();
        await ownReport.Entered.WaitAsync(Bound);
        await _handler.GiveUpAsync(_managers[id], record, executionId).WaitAsync(Bound);
        ownReport.Release();

        var complete = await wire.NotificationAsync("sm.complete", executionId, Bound);
        Assert.True(complete.GetProperty("cancelled").GetBoolean());
        Assert.False(complete.GetProperty("abandoned").GetBoolean(), "a command that had ended was reported as still running");
        var error = await wire.NotificationAsync("sm.error", executionId, Bound);
        Assert.Equal(ConsolePromptBroker.CancelledMessage, error.GetProperty("error").GetString());
    }

    /// <summary>The same at a stop: the command ends after the stop gave its runspace up and before it is reported.</summary>
    [Fact]
    public async Task Stop_OfACommandThatEndsAsItIsGivenUp_DoesNotReportItAsLeftBehind()
    {
        _handler.CancelGrace = TimeSpan.FromMinutes(10);
        using var cleanup = new HeldCleanup();
        var (client, wire) = NewClient();
        var id = await ConnectAsync(client, wire, "stop-ends-at-the-bound");
        _managers[id].StopExecGateTimeout = TimeSpan.FromSeconds(1);
        var executionId = await CancelAtThePromptAsync(client, wire, id, cleanup);
        using var stopsReport = new HeldRepoRead();
        using var ownReport = new HeldRepoRead();
        _handler.Repos = stopsReport.Cache;

        var stopping = Call(client, wire, "sm.stop", new { sessionManagerId = id, processIds = new[] { id } });
        await stopsReport.Entered.WaitAsync(Bound); // the stop is about to report the command as left behind
        _handler.Repos = ownReport.Cache;
        cleanup.Release();
        await ownReport.Entered.WaitAsync(Bound); // and the command has ended
        stopsReport.Release();
        await stopping;

        var complete = await wire.NotificationAsync("sm.complete", executionId, Bound);
        Assert.True(complete.GetProperty("cancelled").GetBoolean());
        Assert.False(complete.GetProperty("abandoned").GetBoolean(), "a command that had ended was reported as left behind");
        var error = await wire.NotificationAsync("sm.error", executionId, Bound);
        Assert.Equal(ConsolePromptBroker.CancelledMessage, error.GetProperty("error").GetString());
        ownReport.Release();
    }

    /// <summary>A cancel sent while that cleanup hangs reports the command given up; it dropped the prompt's reason.</summary>
    [Fact]
    public async Task CancelRunning_OfACommandItsPromptEnded_KeepsThePromptsReason()
    {
        _handler.CancelGrace = TimeSpan.FromMilliseconds(300);
        using var cleanup = new HeldCleanup();
        var (client, wire) = NewClient();
        var id = await ConnectAsync(client, wire, "prompt-then-cancel");
        var executionId = await CancelAtThePromptAsync(client, wire, id, cleanup);

        await Call(client, wire, "sm.cancel", new { sessionId = id, executionId });

        await wire.NotificationAsync("sm.complete", executionId, Bound);
        var error = await wire.NotificationAsync("sm.error", executionId, Bound);
        Assert.StartsWith(ConsolePromptBroker.CancelledMessage, error.GetProperty("error").GetString());
    }

    /// <summary>The same for a session stopped while that cleanup hangs.</summary>
    [Fact]
    public async Task Stop_OfACommandItsPromptEnded_KeepsThePromptsReason()
    {
        _handler.CancelGrace = TimeSpan.FromMinutes(10);
        using var cleanup = new HeldCleanup();
        var (client, wire) = NewClient();
        var id = await ConnectAsync(client, wire, "prompt-then-stop");
        _managers[id].StopExecGateTimeout = TimeSpan.FromSeconds(1);
        var executionId = await CancelAtThePromptAsync(client, wire, id, cleanup);

        var stopped = await Call(client, wire, "sm.stop", new { sessionManagerId = id, processIds = new[] { id } });
        Assert.True(stopped.GetProperty("result").GetProperty("stopped").GetBoolean(), stopped.ToString());

        var complete = await wire.NotificationAsync("sm.complete", executionId, Bound);
        Assert.True(complete.GetProperty("abandoned").GetBoolean());
        var error = await wire.NotificationAsync("sm.error", executionId, Bound);
        Assert.StartsWith(ConsolePromptBroker.CancelledMessage, error.GetProperty("error").GetString());
        Assert.EndsWith(SmRpcHandler.StoppedWhileStuckMessage, error.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Cancel_OfAnUnknownOrFinishedExecution_SaysSo()
    {
        var (client, wire) = NewClient();
        var id = await ConnectAsync(client, wire, "cancel-unknown");

        var unknown = (await Call(client, wire, "sm.cancel", new { sessionId = id, executionId = "nope" }))
            .GetProperty("result");
        Assert.False(unknown.GetProperty("cancelled").GetBoolean());
        Assert.Equal("not-found", unknown.GetProperty("state").GetString());

        var done = await ExecAsync(client, wire, new { sessionId = id, command = "Write-Output done", bashMode = false });
        await wire.NotificationAsync("sm.complete", done, Bound);
        var finished = (await Call(client, wire, "sm.cancel", new { sessionId = id, executionId = done }))
            .GetProperty("result");
        Assert.Equal("completed", finished.GetProperty("state").GetString());
        Assert.Equal(_managers[id].Console.CompletionOf(done), finished.GetProperty("exitCode").GetInt32());

        var idle = (await Call(client, wire, "sm.cancel", new { sessionId = id })).GetProperty("result");
        Assert.Equal("idle", idle.GetProperty("state").GetString());

        var goneManager = (await Call(client, wire, "sm.cancel", new { sessionId = "no-such-manager", executionId = "x" }))
            .GetProperty("result");
        Assert.Equal("not-found", goneManager.GetProperty("state").GetString());
    }

    private async Task WaitUntilRunningAsync(string managerId)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (!_managers[managerId].IsExecuting)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("the command never started");
            await Task.Delay(25);
        }
        // Past the exec gate is not yet inside the pipeline; give BeginInvoke a moment.
        await Task.Delay(300);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var manager in _managers.Values) manager.Dispose();
        foreach (var client in _open) await client.DisposeAsync();
    }
}

/// <summary>
/// A command's cleanup held at a gate: the script calls <see cref="Wait"/>, a .NET call PowerShell's stop cannot
/// interrupt. Public because the script names it; disposing releases it, so no pipeline outlives its test.
/// </summary>
public sealed class HeldCleanup : IDisposable
{
    private static readonly ConcurrentDictionary<string, HeldCleanup> Held = new();
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ManualResetEventSlim _gate = new();
    private volatile bool _finished;

    public HeldCleanup() => Held[Key] = this;

    public string Key { get; } = Guid.NewGuid().ToString("N");
    public Task Entered => _entered.Task;
    public bool Finished => _finished;
    public void Release() => _gate.Set();

    public static void Wait(string key)
    {
        if (!Held.TryGetValue(key, out var held)) return;
        held._entered.TrySetResult();
        held._finished = held._gate.Wait(TestTimeouts.Hang * 2);
    }

    // The gate itself is left to the collector: the held pipeline may still be waking up on it.
    public void Dispose()
    {
        Held.TryRemove(Key, out _);
        _gate.Set();
    }
}

/// <summary>
/// The repository read a command's report makes before it claims the report, held at its first call: whoever is there
/// has decided what to say and has not said it yet. Disposing releases it.
/// </summary>
internal sealed class HeldRepoRead : IDisposable
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ManualResetEventSlim _gate = new();
    private int _calls;

    public HeldRepoRead() => Cache = new RepoIdentityCache(resolve: _ =>
    {
        if (Interlocked.Increment(ref _calls) != 1) return RepoIdentity.NoRepo;
        _entered.TrySetResult();
        _gate.Wait(TestTimeouts.Hang * 2);
        return RepoIdentity.NoRepo;
    });

    public RepoIdentityCache Cache { get; }
    public Task Entered => _entered.Task;
    public void Release() => _gate.Set();
    public void Dispose() => _gate.Set();
}
