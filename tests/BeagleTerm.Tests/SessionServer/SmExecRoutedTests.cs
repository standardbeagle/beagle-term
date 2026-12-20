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
/// <c>sm.execRouted</c>: <c>sm.exec</c> that decides first whether the command needs a terminal.
/// A PowerShell command is queued and acknowledged exactly as <c>sm.exec</c> acknowledges it; a
/// native/TUI command is answered <c>route: "pty"</c> and is never queued or run in the host.
/// Real session managers, so the runspace half of the routing (Get-Command) is exercised.
/// </summary>
[Collection("IntegrationServer")]
[Trait("Category", "Integration")]
public sealed class SmExecRoutedTests : IAsyncLifetime
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private readonly ConcurrentDictionary<string, SessionManagerInstance> _managers = new();
    private readonly ConcurrentDictionary<string, HashSet<string>> _clients = new();
    private readonly ConcurrentDictionary<string, string> _index = new();
    private readonly MemoryStream _output = new();
    private readonly ServerClient _client;
    private readonly SmRpcHandler _handler;

    public SmExecRoutedTests()
    {
        _client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true });
        _handler = new SmRpcHandler(new SessionManagerRegistry(_managers, _clients, _index));
    }

    private async Task<JsonElement> Call(string method, object payload)
    {
        _output.SetLength(0);
        await _handler.HandleAsync(method, _client,
            new JsonRpcRequest(7L, method, JsonSerializer.SerializeToElement(payload)), CancellationToken.None)
            .WaitAsync(Bound);
        // The reply, not a notification an earlier execution wrote while this request waited.
        return Lines().First(l => !l.TryGetProperty("method", out _));
    }

    private JsonElement[] Lines()
        => Encoding.UTF8.GetString(_output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .ToArray();

    private async Task<string> ConnectAsync(string key)
    {
        var connected = await Call("sm.connect", new { connectionKind = "local", sessionKey = key });
        return connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!;
    }

    private int TrackedExecutions()
    {
        var field = typeof(SmRpcHandler).GetField("_runningExecutions", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return ((System.Collections.ICollection)field.GetValue(_handler)!).Count;
    }

    [Fact]
    public async Task PowerShellCommand_IsQueued_AndAnsweredAsThePsRoute()
    {
        var id = await ConnectAsync("routed-ps");

        var reply = await Call(SmRpcHandler.ExecRoutedMethod, new { sessionId = id, command = "Write-Output 1", bashMode = false });

        var result = reply.GetProperty("result");
        Assert.Equal(7L, reply.GetProperty("id").GetInt64());
        Assert.Equal("ps", result.GetProperty("route").GetString());
        Assert.False(string.IsNullOrEmpty(result.GetProperty("executionId").GetString()));
        Assert.Equal(id, result.GetProperty("sessionId").GetString());
    }

    [Theory]
    [InlineData("htop")]
    [InlineData("vim notes.txt")]
    [InlineData("definitely-not-a-command-8c1f")]
    public async Task CommandThatNeedsATerminal_IsRoutedToPty_AndNeverExecuted(string command)
    {
        var id = await ConnectAsync("routed-pty-" + command.GetHashCode().ToString("x"));
        var before = TrackedExecutions();

        var reply = await Call(SmRpcHandler.ExecRoutedMethod, new { sessionId = id, command, bashMode = false });

        var result = reply.GetProperty("result");
        Assert.Equal("pty", result.GetProperty("route").GetString());
        Assert.False(result.TryGetProperty("executionId", out _), "a routed command must not be given an execution");
        Assert.Equal(before, TrackedExecutions());
        // Nothing but the reply was written: no sm.output / sm.complete for a command that never ran.
        Assert.Single(Lines());
    }

    /// <summary>The whole rule over the real runspace: a failed cd, a launch asked about and not started, then Start.</summary>
    [Fact]
    public async Task LaunchRightAfterAFailedCd_IsAskedAbout_UntilConfirmed()
    {
        var id = await ConnectAsync("routed-after-failed-cd");
        await Call("sm.exec", new { sessionId = id, command = "cd /bt-no-such-folder-8c1f", bashMode = false });
        var deadline = DateTime.UtcNow + Bound;
        while (_managers[id].LaunchGuard.Current is null && DateTime.UtcNow < deadline) await Task.Delay(10);

        // Both launch paths ask, and asking starts nothing, so each asks again.
        var check = (await Call(SmRpcHandler.LaunchCheckMethod, new { sessionId = id })).GetProperty("result").GetProperty("confirm");
        Assert.Equal("cd", check.GetProperty("verb").GetString());
        var asked = (await Call(SmRpcHandler.ExecRoutedMethod, new { sessionId = id, command = "htop", bashMode = false })).GetProperty("result");
        Assert.Equal("confirm", asked.GetProperty("route").GetString());
        Assert.Equal(_managers[id].Cwd, asked.GetProperty("confirm").GetProperty("cwd").GetString());

        var started = await Call(SmRpcHandler.ExecRoutedMethod, new { sessionId = id, command = "htop", bashMode = false, launchConfirmed = true });
        Assert.Equal("pty", started.GetProperty("result").GetProperty("route").GetString());
        // The launch is the latest command now: nothing more is asked.
        var next = (await Call(SmRpcHandler.LaunchCheckMethod, new { sessionId = id })).GetProperty("result");
        Assert.False(next.TryGetProperty("confirm", out _), next.GetRawText());   // the wire omits a null
    }

    [Fact]
    public async Task PtyRoute_DoesNotClaimTheManager()
    {
        var id = await ConnectAsync("routed-held-elsewhere");
        _managers[id].Reattach("another-window");

        // Routing to a PTY never touched ownership (ps.resolveCommand did not), so it is answered.
        var reply = await Call(SmRpcHandler.ExecRoutedMethod, new { sessionId = id, command = "htop", bashMode = false });

        Assert.Equal("pty", reply.GetProperty("result").GetProperty("route").GetString());
        Assert.True(_managers[id].IsOwnedBy("another-window"));
    }

    [Fact]
    public async Task PowerShellRoute_OfAManagerAnotherLiveWindowHolds_IsRefusedAsSmExecRefuses()
    {
        var id = await ConnectAsync("routed-ps-held");
        _managers[id].Reattach("another-window");

        var refused = await Call(SmRpcHandler.ExecRoutedMethod, new { sessionId = id, command = "Write-Output 1", bashMode = false });

        Assert.Equal(OwnershipGuard.RefusedMessage, refused.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal(7L, refused.GetProperty("id").GetInt64());
    }

    [Fact]
    public async Task UnknownManager_IsTheSameErrorSmExecGives()
    {
        var viaExec = await Call("sm.exec", new { sessionId = "sm-gone", command = "htop", bashMode = false });
        var viaRouted = await Call(SmRpcHandler.ExecRoutedMethod, new { sessionId = "sm-gone", command = "htop", bashMode = false });

        Assert.Equal(viaExec.GetProperty("error").GetProperty("message").GetString(),
            viaRouted.GetProperty("error").GetProperty("message").GetString());
    }

    /// <summary>
    /// ResolveCommandForPty WAITS for a running command rather than answering busy (the caller is
    /// about to queue anyway). The folded route must keep that: a TUI typed while a command runs is
    /// still routed to a PTY, not refused.
    /// </summary>
    [Fact]
    public async Task RoutingWhileACommandRuns_WaitsForIt_RatherThanReportingBusy()
    {
        var id = await ConnectAsync("routed-behind-running");
        var running = await Call("sm.exec", new { sessionId = id, command = "Start-Sleep -Milliseconds 1500", bashMode = false });
        Assert.True(running.TryGetProperty("result", out _), running.GetRawText());
        // Until the queue has the pipeline on the runspace there is nothing to wait behind.
        var runningBySession = (System.Collections.IDictionary)typeof(SmRpcHandler)
            .GetField("_runningExecutionBySession", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_handler)!;
        var deadline = DateTime.UtcNow + Bound;
        while (!runningBySession.Contains(id) && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.True(runningBySession.Contains(id), "the command never started");

        var reply = await Call(SmRpcHandler.ExecRoutedMethod, new { sessionId = id, command = "htop", bashMode = false });

        Assert.True(reply.TryGetProperty("result", out var result), reply.GetRawText());
        Assert.Equal("pty", result.GetProperty("route").GetString());
        // It waited: the running command finished while the routing stood behind it.
        Assert.Contains(Lines(), l => l.TryGetProperty("method", out var m) && m.GetString() == "sm.complete");
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var manager in _managers.Values) manager.Dispose();
        await _client.DisposeAsync();
    }
}
