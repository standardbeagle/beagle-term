using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.PowerShell;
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
/// Through a real runspace, with <c>TabExpansion2</c> replaced by one that says when it is running and
/// then waits for a release this test never gives, and with the engine's own 2s limit switched off.
/// The cancel is then the only thing that can end the completion, so the next command finishing IS the
/// proof, at any speed. It used to sleep past the 2s limit and cancel after 300 ms: on a runner that
/// stalled for the difference, the limit answered first and there was nothing left to cancel.
/// Serial collection: the limit's override is process-wide.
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

    private const string RunningKey = "CompletionCancellationTests.running";
    private const string ReleaseKey = "CompletionCancellationTests.release";
    private readonly TaskCompletionSource _running = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ManualResetEventSlim _release = new();

    public async Task InitializeAsync()
    {
        AppDomain.CurrentDomain.SetData(RunningKey, _running);
        AppDomain.CurrentDomain.SetData(ReleaseKey, _release);
        PowerShellCompletionEngine.CompletionTimeoutMsForTest = Timeout.Infinite;
        (_server, _bridge) = await InProcessSessionServer.CreateAsync();
        _bridge.NotificationReceived += (_, e) =>
        {
            if (e.Method != "sm.complete" || e.Params is not { } p) return;
            if (p.TryGetProperty("executionId", out var x) && x.GetString() is { } id)
                Completion(id).TrySetResult(p.Clone());
        };
    }

    public async Task DisposeAsync()
    {
        // A completion the cancel did not stop must not outlive the test, or keep the daemon from closing.
        _release.Set();
        PowerShellCompletionEngine.CompletionTimeoutMsForTest = null;
        await _server.DisposeAsync();
        AppDomain.CurrentDomain.SetData(RunningKey, null);
        AppDomain.CurrentDomain.SetData(ReleaseKey, null);
    }

    private TaskCompletionSource<JsonElement> Completion(string executionId)
        => _completes.GetOrAdd(executionId,
            _ => new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously));

    private async Task ExecAsync(string smId, string command)
    {
        // Bounded too: queued behind a completion that never ends, this request gets no answer, and the
        // daemon's progress ticks keep restarting the bridge's own deadline.
        var exec = await _bridge.SendRequestAsync("sm.exec", new { command, sessionId = smId, bashMode = false })
            .WaitAsync(TestTimeouts.Hang);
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

        await ExecAsync(smId, $$"""
            function global:TabExpansion2 {
                param($inputScript, $cursorColumn)
                [AppDomain]::CurrentDomain.GetData('{{RunningKey}}').TrySetResult()
                $release = [AppDomain]::CurrentDomain.GetData('{{ReleaseKey}}')
                while (-not $release.Wait(20)) { }
            }
            """);
        await ExecAsync(smId, "$null"); // warm

        using var abandon = new CancellationTokenSource();
        var completion = _bridge.SendRequestAsync("sm.getCompletions",
            new { sessionManagerId = smId, input = "Get-Chi", cursorPosition = 7 }, abandon.Token);
        // Running: TabExpansion2 holds the runspace, and cannot return. An answer before that is a completion
        // that never ran, which would make the rest of this test prove nothing.
        if (await Task.WhenAny(_running.Task, completion).WaitAsync(TestTimeouts.Hang) == completion)
            Assert.Fail($"the completion answered without running TabExpansion2: {(await completion).Result}");
        abandon.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion.WaitAsync(TestTimeouts.Hang));

        var sw = Stopwatch.StartNew();
        await ExecAsync(smId, "'after'");
        sw.Stop();
        Assert.False(_release.IsSet);

        var line = $"command after an abandoned running completion: {sw.Elapsed.TotalMilliseconds:F0} ms";
        _out.WriteLine(line);
        BeagleTerm.Tests.Perf.CommandPathLatencyProbe.AppendToReport([$"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {line}"]);
        // How long stopping it took is a budget, reported when exceeded and never failed.
        PerfBudget.Check("command after an abandoned running completion", sw.Elapsed, TimeSpan.FromMilliseconds(1200));
    }
}
