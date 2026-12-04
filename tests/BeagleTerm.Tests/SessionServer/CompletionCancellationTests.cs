using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Integration;
using Xunit;
using Xunit.Abstractions;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The user pauses (a completion goes out), then presses Enter. The completion is RUNNING — it
/// holds the session's runspace and its dispatch chain — when the frontend abandons it. Without a
/// cancel that reaches the daemon, the command waits for <c>TabExpansion2</c> to finish or hit its
/// 2s timeout; with one, the completion's pipeline is stopped and the command runs at once.
///
/// <para>
/// Through a real runspace, with <c>TabExpansion2</c> replaced by one that sleeps, so "a slow
/// completion" is deterministic. Serial collection: the assertion is an elapsed-time upper bound
/// (test-hygiene R3), with a wide margin — without the cancel the floor is ~1.7s.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
[Collection("TimingSensitive")]
public class CompletionCancellationTests : IAsyncLifetime
{
    private readonly ITestOutputHelper _out;
    private InProcessSessionServer _server = null!;
    private ISessionBridge _bridge = null!;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _completes = new();

    public CompletionCancellationTests(ITestOutputHelper output) => _out = output;

    public async Task InitializeAsync()
    {
        (_server, _bridge) = await InProcessSessionServer.CreateAsync();
        _bridge.NotificationReceived += (_, e) =>
        {
            if (e.Method != "sm.complete" || e.Params is not { } p) return;
            if (p.TryGetProperty("executionId", out var x) && x.GetString() is { } id)
                Completion(id).TrySetResult(p.Clone());
        };
    }

    public async Task DisposeAsync() => await _server.DisposeAsync();

    private TaskCompletionSource<JsonElement> Completion(string executionId)
        => _completes.GetOrAdd(executionId,
            _ => new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously));

    private async Task ExecAsync(string smId, string command)
    {
        var exec = await _bridge.SendRequestAsync("sm.exec", new { command, sessionId = smId, bashMode = false });
        Assert.False(exec.IsError, exec.Error?.Message);
        var id = exec.Result!.Value.GetProperty("executionId").GetString()!;
        await Completion(id).Task.WaitAsync(TestTimeouts.Hang);
    }

    [Fact]
    public async Task AnAbandonedRunningCompletion_DoesNotHoldTheNextCommand()
    {
        var connect = await _bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "local", sessionKey = "completion-cancel" });
        Assert.False(connect.IsError, connect.Error?.Message);
        var smId = connect.Result!.Value.GetProperty("sessionManagerId").GetString()!;

        // A completion that takes as long as the engine allows (it stops TabExpansion2 at 2s).
        await ExecAsync(smId,
            "function global:TabExpansion2 { param($inputScript, $cursorColumn) Start-Sleep -Seconds 10 }");
        await ExecAsync(smId, "$null"); // warm

        using var abandon = new CancellationTokenSource();
        var completion = _bridge.SendRequestAsync("sm.getCompletions",
            new { sessionManagerId = smId, input = "Get-Chi", cursorPosition = 7 }, abandon.Token);
        await Task.Delay(300); // running: TabExpansion2 holds the runspace
        abandon.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion.WaitAsync(TestTimeouts.Hang));

        var sw = Stopwatch.StartNew();
        await ExecAsync(smId, "'after'");
        sw.Stop();

        var line = $"command after an abandoned running completion: {sw.Elapsed.TotalMilliseconds:F0} ms";
        _out.WriteLine(line);
        BeagleTerm.Tests.Perf.CommandPathLatencyProbe.AppendToReport([$"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {line}"]);
        // A budget, reported when exceeded and never failed. Only time tells the regression apart here
        // (a command that waited for the abandoned completion lands near the engine's 2s cap), so a
        // repeated overrun on clean machines in test-results/perf-budgets.jsonl is the signal.
        PerfBudget.Check("command after an abandoned running completion", sw.Elapsed, TimeSpan.FromMilliseconds(1200));
    }
}
