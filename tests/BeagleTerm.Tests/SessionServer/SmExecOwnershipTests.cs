using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// sm.exec / sm.cancel ownership: executions are bound to the manager they were submitted to, and
/// another live window's manager is refused exactly as sm.stop / sm.disconnect refuse it.
/// </summary>
[Collection("IntegrationServer")]
[Trait("Category", "Integration")]
public sealed class SmExecOwnershipTests : IAsyncLifetime
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private readonly ConcurrentDictionary<string, SessionManagerInstance> _managers = new();
    private readonly ConcurrentDictionary<string, HashSet<string>> _clients = new();
    private readonly ConcurrentDictionary<string, string> _index = new();
    private readonly MemoryStream _output = new();
    private readonly ServerClient _client;
    private readonly SmRpcHandler _handler;

    public SmExecOwnershipTests()
    {
        _client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true });
        _handler = new SmRpcHandler(new SessionManagerRegistry(_managers, _clients, _index));
    }

    private async Task<JsonElement> Call(string method, object payload)
    {
        _output.SetLength(0);
        await _handler.HandleAsync(method, _client,
            new JsonRpcRequest(1L, method, JsonSerializer.SerializeToElement(payload)), CancellationToken.None)
            .WaitAsync(Bound);
        // The first JSON line is the reply; later lines (if any) are notifications.
        var text = Encoding.UTF8.GetString(_output.ToArray());
        return JsonDocument.Parse(text.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0]).RootElement.Clone();
    }

    private async Task<string> ConnectAsync(string key)
    {
        var connected = await Call("sm.connect", new { connectionKind = "local", sessionKey = key });
        return connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
    }

    private CancellationTokenSource TrackedCts(string executionId)
    {
        // ExecutionRecord is private; read its Cts so the check survives the execution finishing
        // (and being untracked) right after a cancel.
        var field = typeof(SmRpcHandler).GetField("_runningExecutions", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var dict = (System.Collections.IDictionary)field.GetValue(_handler)!;
        var record = dict[executionId] ?? throw new InvalidOperationException("execution not tracked");
        return (CancellationTokenSource)record.GetType().GetProperty("Cts")!.GetValue(record)!;
    }

    [Fact]
    public async Task Exec_RefusesAManagerAnotherLiveWindowHolds()
    {
        var id = await ConnectAsync("exec-held-elsewhere");
        _managers[id].Reattach("another-window");

        var refused = await Call("sm.exec", new { sessionId = id, command = "1", bashMode = false });

        var error = refused.GetProperty("error");
        Assert.Equal(OwnershipGuard.RefusedMessage, error.GetProperty("message").GetString());
        Assert.Equal("another-window", error.GetProperty("data").GetProperty("holderClientId").GetString());
    }

    /// <summary>
    /// A holder whose read loop has ended holds nothing, although its disconnect cleanup (which is
    /// what marks the manager detached) has not run yet. The exec that arrived in that window was
    /// refused as held by another window — a window that would never send another byte.
    /// </summary>
    [Fact]
    public async Task Exec_TakesOverAManagerWhoseHolderStoppedReading()
    {
        var registry = new ConcurrentDictionary<string, ServerClient>();
        var handler = new SmRpcHandler(new SessionManagerRegistry(_managers, _clients, _index), clients: registry);
        await using var gone = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(new MemoryStream()) { AutoFlush = true });
        registry[gone.Id] = gone;
        registry[_client.Id] = _client;

        var id = await ConnectAsync("exec-holder-gone");
        _managers[id].Reattach(gone.Id);
        gone.MarkReadLoopEnded();

        _output.SetLength(0);
        await handler.HandleAsync("sm.exec", _client, new JsonRpcRequest(1L, "sm.exec",
            JsonSerializer.SerializeToElement(new { sessionId = id, command = "1", bashMode = false })),
            CancellationToken.None).WaitAsync(Bound);
        var reply = JsonDocument.Parse(Encoding.UTF8.GetString(_output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)[0]).RootElement;

        Assert.True(reply.TryGetProperty("result", out _), reply.GetRawText());
        Assert.True(_managers[id].IsOwnedBy(_client.Id));
    }

    /// <summary>
    /// The client hears "finished" before the daemon drops the execution's record. A clear sent on that word found the
    /// record, took the command for running and left its output; a stop in the same moment would have run it again.
    /// </summary>
    [Fact]
    public async Task ACommandReportedFinished_IsClearedAndNotRunAgain_WhileItsRecordIsStillHeld()
    {
        var id = await ConnectAsync("clear-on-finished");
        var exec = await Call("sm.exec", new { sessionId = id, command = "'clear-' + 'me'", bashMode = false });
        var executionId = exec.GetProperty("result").GetProperty("executionId").GetString()!;
        var deadline = DateTime.UtcNow + Bound;
        while (_handler.TrackedExecutionCount > 0 && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.Equal(0, _handler.TrackedExecutionCount);

        // The moment between the two: the record is back, unfinished first, then settled.
        using var cts = new CancellationTokenSource();
        var record = new SmExecutionRecord(id, cts) { Command = "'clear-' + 'me'" };
        var field = typeof(SmRpcHandler).GetField("_runningExecutions", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ((ConcurrentDictionary<string, SmExecutionRecord>)field.GetValue(_handler)!)[executionId] = record;

        Assert.False(string.IsNullOrEmpty(Assert.Single(_handler.RunningWork()).Folder)); // where its session is
        var early = await Call("sm.clearOutput", new { sessionId = id, processIds = new[] { id } });
        Assert.Equal(0, early.GetProperty("result").GetProperty("cleared").GetInt32());

        Assert.True(record.TrySettle(() => { }));

        Assert.Empty(_handler.RunningWork());
        var clear = await Call("sm.clearOutput", new { sessionId = id, processIds = new[] { id } });
        Assert.Equal(1, clear.GetProperty("result").GetProperty("cleared").GetInt32());
        var history = await Call("sm.getHistory", new { sessionId = id });
        Assert.DoesNotContain(executionId, history.GetProperty("result").GetProperty("entries").GetRawText());
    }

    [Fact]
    public async Task UntargetedCancel_RefusesAManagerAnotherLiveWindowHolds()
    {
        var id = await ConnectAsync("cancel-held-elsewhere");
        _managers[id].Reattach("another-window");

        var refused = await Call("sm.cancel", new { sessionId = id });

        Assert.Equal(OwnershipGuard.RefusedMessage, refused.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task TargetedCancel_NamingADifferentManager_DoesNotCancelTheExecution()
    {
        var a = await ConnectAsync("cancel-a");
        var b = await ConnectAsync("cancel-b");
        var exec = await Call("sm.exec", new { sessionId = a, command = "Start-Sleep -Seconds 60", bashMode = false });
        var executionId = exec.GetProperty("result").GetProperty("executionId").GetString()!;
        var cts = TrackedCts(executionId);

        // Naming B (which this client may act on) must not reach A's execution.
        var wrong = await Call("sm.cancel", new { sessionId = b, executionId });
        Assert.True(wrong.TryGetProperty("result", out _));
        Assert.False(cts.IsCancellationRequested, "an execution of manager A was cancelled by naming manager B");

        // Naming its own manager does cancel it.
        await Call("sm.cancel", new { sessionId = a, executionId });
        Assert.True(cts.IsCancellationRequested);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var manager in _managers.Values) manager.Dispose();
        await _client.DisposeAsync();
    }
}
