using System.Diagnostics;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.PtyHosting;

/// <summary>
/// One request to the PTY host starts one program. A host that was asked and did not answer in time (or went away) may have
/// started it, and it used to be started a second time beside the first. The states are in
/// <c>tests/Statewalk/models/checked/pty-host-spawn.kdl</c>.
/// </summary>
[Trait("Category", "Integration")]
[Collection("PtyHost")]
public sealed class PtyHostSpawnOnceTests : IAsyncLifetime
{
    private readonly ShortSocketDir _temp = ShortSocketDir.Create("spawnonce");
    private PtyHostRouting.Options _options = null!;
    private PtyHostClient _server = null!;
    private PtyHostClient _looker = null!;

    private string Starts => Path.Combine(_temp.Path, "starts");

    public async Task InitializeAsync()
    {
        _options = PtyHostTests.NewOptions(Path.Combine(_temp.Path, "r"));
        PtyHostRouting.Configure(_options);
        using var cts = new CancellationTokenSource(TestTimeouts.Hang);
        _server = await PtyHostRouting.GetAsync(cts.Token) ?? throw new InvalidOperationException("no PTY host");
        _looker = await PtyHostClient.ConnectAsync(_options.PipeName, TestTimeouts.Hang, cts.Token) ?? throw new InvalidOperationException("no second client");
    }

    public async Task DisposeAsync()
    {
        try
        {
            foreach (var s in await _looker.ListAsync(CancellationToken.None))
                _looker.SendControl(new System.Text.Json.Nodes.JsonObject { ["op"] = "close", ["session"] = s.Session });
            await UntilSessionsAsync(0);
        }
        catch (IOException) { /* already gone */ }
        await _looker.DisposeAsync();
        await PtyHostRouting.ResetForTestsAsync();
        _temp.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHostThatAnswersTooLate_StartedItOnce_AndWhatNobodyHoldsIsEnded(bool stdio)
    {
        var gate = await HoldAnswersAsync();
        try
        {
            _server.SpawnAnswerWithin = TimeSpan.FromMilliseconds(200);
            await Assert.ThrowsAsync<PtyHostSpawnUnsureException>(() => StartAsync(stdio, CancellationToken.None));
            await UntilSessionsAsync(1);
            await UntilStartedAsync();
        }
        finally { Release(gate); }

        await UntilSessionsAsync(0); // the late answer names a session nobody holds
        Assert.Single(await File.ReadAllLinesAsync(Starts));
    }

    [Fact]
    public async Task ACallerThatCancels_LeavesNoProgramBehind()
    {
        var gate = await HoldAnswersAsync();
        try
        {
            using var cts = new CancellationTokenSource();
            var start = StartAsync(stdio: false, cts.Token);
            await UntilSessionsAsync(1);
            await cts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(TestTimeouts.Hang));
        }
        finally { Release(gate); }
        await UntilSessionsAsync(0);
    }

    [Fact]
    public async Task AConnectionLostWhileItWaits_IsNotAReasonToStartItAgain()
    {
        var gate = await HoldAnswersAsync();
        try
        {
            var start = StartAsync(stdio: false, CancellationToken.None);
            await UntilStartedAsync();
            await _server.DisposeAsync();
            await Assert.ThrowsAsync<PtyHostSpawnUnsureException>(() => start.WaitAsync(TestTimeouts.Hang));
        }
        finally { Release(gate); }
        Assert.Single(await File.ReadAllLinesAsync(Starts));
        Assert.Single(await _looker.ListAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AConnectionThatWasClosedAlready_WasNeverAsked()
    {
        await _server.DisposeAsync();
        await Assert.ThrowsAsync<PtyHostNotAskedException>(() => _server.SpawnAsync(Program(), CancellationToken.None));
        Assert.Empty(await _looker.ListAsync(CancellationToken.None));
    }

    /// <summary>A program that notes its start in a file and stays.</summary>
    private PtyOptions Program() => PtyHostTests.Shell(OperatingSystem.IsWindows()
        ? $"Add-Content -LiteralPath '{Starts}' -Value started; Start-Sleep -Seconds 600"
        : $"echo started >> '{Starts}'; exec sleep 600");

    private Task<IPtyConnection> StartAsync(bool stdio, CancellationToken ct)
    {
        var program = Program();
        return stdio
            ? PipeProcessConnection.SpawnAsync(program.App, program.CommandLine, program.Cwd, program.Environment, ct)
            : PortaPtySpawn.SpawnAsync(program, ct);
    }

    /// <summary>From here on the host's answers wait. The read that is under way takes one more, so it is given one.</summary>
    private async Task<TaskCompletionSource> HoldAnswersAsync()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.ReadsHeldForTests = gate.Task;
        await _server.ListAsync(CancellationToken.None);
        return gate;
    }

    private void Release(TaskCompletionSource gate)
    {
        _server.ReadsHeldForTests = null;
        gate.SetResult();
    }

    private Task UntilStartedAsync() => UntilAsync(() => Task.FromResult(File.Exists(Starts) && new FileInfo(Starts).Length > 0), "the program to start");

    private Task UntilSessionsAsync(int count) => UntilAsync(
        async () => (await _looker.ListAsync(CancellationToken.None)).Count(s => !s.Exited) == count, $"the host to hold {count} running sessions");

    private static async Task UntilAsync(Func<Task<bool>> holds, string what)
    {
        var sw = Stopwatch.StartNew();
        while (!await holds())
        {
            if (sw.Elapsed > TestTimeouts.Hang) throw new TimeoutException($"waited for {what}");
            await Task.Delay(50);
        }
    }
}
