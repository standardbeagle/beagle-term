using System.Collections.Concurrent;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Integration;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Regression tests for sm.cancel stopping the WRONG execution.
///
/// sm.exec calls serialize on a session's runspace: a second exec (B) queues behind a
/// still-running first exec (A). The old sm.cancel unconditionally called sm.Cancel() ->
/// _host.Cancel(), which stops the runspace's CURRENTLY-running pipeline. So cancelling a
/// still-queued B wrongly stopped the running A. The fix stops the runspace only when the
/// cancelled executionId is the one actually running; a queued execution is cancelled via
/// its own CTS and no-ops when dequeued.
///
/// SessionServer integration tests are excluded from the fast gate (Category=Integration),
/// so run these directly, e.g.:
///   dotnet test tests/BeagleTerm.Tests/BeagleTerm.Tests.csproj --filter FullyQualifiedName~SmCancelTargeting
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class SmCancelTargetingTests
{
    /// <summary>Collects sm.complete exit codes keyed by executionId.</summary>
    private sealed class CompleteTracker
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource<int>> _completes = new();

        public void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Method != "sm.complete" || e.Params is not { } p) return;
            if (!p.TryGetProperty("executionId", out var idEl) || idEl.GetString() is not { } id) return;
            var code = p.TryGetProperty("exitCode", out var ecEl) ? ecEl.GetInt32() : 0;
            Complete(id).TrySetResult(code);
        }

        public TaskCompletionSource<int> Complete(string execId) =>
            _completes.GetOrAdd(execId,
                _ => new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    private static async Task<string> ExecAsync(ISessionBridge bridge, string command)
    {
        // bashMode:false so PowerShell commands are not routed through the bash transpiler.
        var resp = await bridge.SendRequestAsync("sm.exec", new { command, bashMode = false });
        Assert.False(resp.IsError, $"sm.exec failed: {resp.Error?.Message}");
        return resp.Result!.Value.GetProperty("executionId").GetString()!;
    }

    private static string TempPath(string tag) =>
        Path.Combine(Path.GetTempPath(), $"beagle-smcancel-{tag}-{Guid.NewGuid():N}.txt");

    private static async Task WaitForFileAsync(string path, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path)) return;
            await Task.Delay(25);
        }
        throw new TimeoutException($"File '{path}' was not created within {timeout}");
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }

    // --- Acceptance case 1: cancel a QUEUED execution -> the running one survives ---

    [Fact]
    public async Task CancelQueuedExecution_DoesNotStopRunningExecution()
    {
        var (server, bridge) = await InProcessSessionServer.CreateAsync();
        await using var _ = server;

        var tracker = new CompleteTracker();
        bridge.NotificationReceived += tracker.OnNotification;
        try
        {
            var fileA = TempPath("A-done");
            var fileB = TempPath("B-ran");

            // A sleeps (still running), then writes fileA. B queues behind A and writes fileB.
            var a = await ExecAsync(bridge,
                $"Start-Sleep -Milliseconds 2500; Set-Content -LiteralPath '{fileA}' 'A'");
            var b = await ExecAsync(bridge,
                $"Set-Content -LiteralPath '{fileB}' 'B'");

            // Cancel the QUEUED B. This must NOT disturb the running A.
            var cancelResp = await bridge.SendRequestAsync("sm.cancel", new { executionId = b });
            Assert.False(cancelResp.IsError, $"sm.cancel failed: {cancelResp.Error?.Message}");

            // A runs to completion (exit 0, side-effect present) despite B's cancel.
            var aExit = await tracker.Complete(a).Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(0, aExit);
            Assert.True(File.Exists(fileA),
                "Running A must complete (fileA written) even though the queued B was cancelled");

            // B was cancelled while queued -> it no-ops and never runs.
            var bExit = await tracker.Complete(b).Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(-1, bExit);
            Assert.False(File.Exists(fileB), "Cancelled queued B must never execute");

            TryDelete(fileA);
            TryDelete(fileB);
        }
        finally
        {
            bridge.NotificationReceived -= tracker.OnNotification;
        }
    }

    // --- Acceptance case 2: cancel the RUNNING execution -> it stops, queued one proceeds ---

    [Fact]
    public async Task CancelRunningExecution_StopsItAndLetsQueuedProceed()
    {
        var (server, bridge) = await InProcessSessionServer.CreateAsync();
        await using var _ = server;

        var tracker = new CompleteTracker();
        bridge.NotificationReceived += tracker.OnNotification;
        try
        {
            var fileAStart = TempPath("A-start");
            var fileA = TempPath("A-done");
            var fileB = TempPath("B-ran");

            // A signals start, sleeps long, then writes fileA (must never happen — we cancel A).
            var a = await ExecAsync(bridge,
                $"Set-Content -LiteralPath '{fileAStart}' 's'; Start-Sleep -Milliseconds 5000; " +
                $"Set-Content -LiteralPath '{fileA}' 'A'");
            var b = await ExecAsync(bridge,
                $"Set-Content -LiteralPath '{fileB}' 'B'");

            // Wait until A is actually running on the runspace.
            await WaitForFileAsync(fileAStart, TimeSpan.FromSeconds(30));

            // Cancel the RUNNING A.
            var cancelResp = await bridge.SendRequestAsync("sm.cancel", new { executionId = a });
            Assert.False(cancelResp.IsError, $"sm.cancel failed: {cancelResp.Error?.Message}");

            // A is stopped mid-flight (exit -1, post-sleep write never happens).
            var aExit = await tracker.Complete(a).Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(-1, aExit);
            Assert.False(File.Exists(fileA), "Cancelled A must not reach its post-sleep write");

            // B proceeds once A is out of the way.
            var bExit = await tracker.Complete(b).Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(0, bExit);
            Assert.True(File.Exists(fileB), "Queued B must run after the running A is cancelled");

            TryDelete(fileAStart);
            TryDelete(fileA);
            TryDelete(fileB);
        }
        finally
        {
            bridge.NotificationReceived -= tracker.OnNotification;
        }
    }
}
