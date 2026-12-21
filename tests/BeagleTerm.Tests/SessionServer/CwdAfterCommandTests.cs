using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.Integration;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The daemon's record of a session's directory (<see cref="SessionManagerInstance.Cwd"/>) is what the file tree,
/// completion, the prompt and every spawn use. It is read after each command, however the command ended, and a
/// read that fails is never taken for "it did not move".
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public sealed class CwdAfterCommandTests : IDisposable
{
    // A real directory to move to that is not where the session starts: the test's own.
    private readonly TestTempDir _elsewhere = TestTempDir.Create("cwd");
    private string Elsewhere => _elsewhere.Path;

    private readonly SessionManagerInstance _sm = new("cwd-after-command", "test");

    public CwdAfterCommandTests() => Assert.NotEqual(Elsewhere, _sm.Cwd);

    public void Dispose()
    {
        _sm.Dispose();
        _elsewhere.Dispose();
    }

    private Task RunAsync(string command, CancellationToken ct = default) =>
        _sm.ExecuteAsync(command, _ => { }, _ => { }, _ => { }, ct).WaitAsync(TestTimeouts.Hang);

    [Fact]
    public async Task ACommandThatMovedAndThenThrew_LeavesTheNewDirectory()
    {
        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync($"Set-Location '{Elsewhere}'; throw 'after the move'"));

        Assert.Equal(Elsewhere, _sm.Cwd);
    }

    [Fact]
    public async Task ACommandCancelledAfterItMoved_LeavesTheNewDirectory()
    {
        using var cancel = new CancellationTokenSource();
        var run = _sm.ExecuteAsync($"Set-Location '{Elsewhere}'; 'moved'; Start-Sleep -Seconds 600",
            output => cancel.Cancel(), obj => cancel.Cancel(), _ => { }, cancel.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TestTimeouts.Hang));

        Assert.Equal(Elsewhere, _sm.Cwd);
    }

    [Fact]
    public async Task ReadingTheDirectory_RunsNoCommandOfTheUsers()
    {
        // The read was a Get-Location pipeline of its own: one that failed left the old directory, silently.
        await RunAsync($"function global:Get-Location {{ throw 'not now' }}; Set-Location '{Elsewhere}'");

        Assert.Equal(Elsewhere, _sm.Cwd);
    }

    [Fact]
    public async Task AFailedRead_IsReadAgainBeforeTheNextAnswer()
    {
        var reads = 0;
        _sm.BeforeLocationReadForTest = () =>
        {
            if (++reads == 1) throw new InvalidOperationException("the runspace was in use");
        };

        await RunAsync($"Set-Location '{Elsewhere}'");

        Assert.Equal(1, reads);
        Assert.Equal(Elsewhere, _sm.GetEnvironmentInfo().Cwd);
        Assert.Equal(2, reads);
        Assert.Equal(Elsewhere, _sm.Cwd);
        Assert.Equal(2, reads); // known again: no further reads
    }

    [Theory]
    [InlineData("Env:")]
    [InlineData("Variable:")]
    [InlineData("Function:")]
    public async Task ADirectoryOnAnotherDrive_ReadsAsGetLocationPrintsIt(string drive)
    {
        var printed = new List<string>();
        await _sm.ExecuteAsync($"Set-Location {drive}; [string](Get-Location)",
            output => printed.Add(output.Content.Trim()), obj => printed.Add(obj.ToString() ?? ""), _ => { })
            .WaitAsync(TestTimeouts.Hang);

        Assert.Contains(_sm.Cwd, printed);
        Assert.StartsWith(drive, _sm.Cwd);
    }
}

/// <summary><c>ps.cancel</c> with an execution id stops that command or nothing: never the command after it.</summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public sealed class PsCancelNamesItsCommandTests : IAsyncLifetime
{
    private InProcessSessionServer _server = null!;
    private ISessionBridge _bridge = null!;

    public async Task InitializeAsync() => (_server, _bridge) = await InProcessSessionServer.CreateAsync();
    public async Task DisposeAsync() => await _server.DisposeAsync();

    [Fact]
    public async Task ALateCancel_LeavesTheRunningCommandAlone()
    {
        Assert.Equal((0, false), await CompleteAsync("late", "$null"));

        using var dir = TestTempDir.Create("cancel");
        var marker = dir.File("marker");
        {
            // Runs until the marker appears, so the cancel lands while it runs.
            var next = StartAsync("next", $"while (-not (Test-Path '{marker}')) {{ Start-Sleep -Milliseconds 20 }}");
            await next.Accepted;

            var reply = await _bridge.SendRequestAsync("ps.cancel", new { executionId = "late" });
            Assert.False(reply.IsError, reply.Error?.Message);
            Assert.False(reply.Result!.Value.GetProperty("cancelled").GetBoolean());

            await File.WriteAllTextAsync(marker, "");
            Assert.Equal((0, false), await next.Ending.WaitAsync(TestTimeouts.Hang));
        }
    }

    [Fact]
    public async Task ANamedCancel_StopsTheRunningCommand_AndAQueuedOneNeverRuns()
    {
        var running = StartAsync("running", "Start-Sleep -Seconds 600");
        await running.Accepted;
        var queued = StartAsync("queued", "Start-Sleep -Seconds 600");
        await queued.Accepted;

        foreach (var id in new[] { "queued", "running" })
        {
            var reply = await _bridge.SendRequestAsync("ps.cancel", new { executionId = id });
            Assert.True(reply.Result!.Value.GetProperty("cancelled").GetBoolean());
        }

        Assert.Equal((-1, true), await running.Ending.WaitAsync(TestTimeouts.Hang));
        Assert.Equal((-1, true), await queued.Ending.WaitAsync(TestTimeouts.Hang));
    }

    private async Task<(int ExitCode, bool Cancelled)> CompleteAsync(string executionId, string command)
    {
        var started = StartAsync(executionId, command);
        await started.Accepted;
        return await started.Ending.WaitAsync(TestTimeouts.Hang);
    }

    private (Task Accepted, Task<(int ExitCode, bool Cancelled)> Ending) StartAsync(string executionId, string command)
    {
        var done = new TaskCompletionSource<(int, bool)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _bridge.NotificationReceived += (_, e) =>
        {
            if (e.Method == "ps.complete" && e.Params is { } p && p.GetProperty("executionId").GetString() == executionId)
                done.TrySetResult((p.GetProperty("exitCode").GetInt32(), p.TryGetProperty("cancelled", out var c) && c.GetBoolean()));
        };
        return (AcceptAsync(), done.Task);

        async Task AcceptAsync()
        {
            var reply = await _bridge.SendRequestAsync("ps.execute", new { command, executionId });
            Assert.False(reply.IsError, reply.Error?.Message);
        }
    }
}
