using System.Diagnostics;
using BeagleTerm.PtyHost.Protocol;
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
    private PtyHostClient? _second;
    private PtyHostClient _looker => _second ?? throw new InvalidOperationException("not connected");

    private string Starts => Path.Combine(_temp.Path, "starts");

    public async Task InitializeAsync()
    {
        _options = PtyHostTests.NewOptions(Path.Combine(_temp.Path, "r"));
        PtyHostRouting.Configure(_options);
        using var cts = new CancellationTokenSource(TestTimeouts.Hang);
        _server = await PtyHostRouting.GetAsync(cts.Token) ?? throw new InvalidOperationException("no PTY host");
        _second = await PtyHostClient.ConnectAsync(_options.PipeName, TestTimeouts.Hang, cts.Token) ?? throw new InvalidOperationException("no second client");
    }

    public async Task DisposeAsync()
    {
        if (_second is not null)
        {
            try
            {
                foreach (var s in await _second.ListAsync(CancellationToken.None))
                    _second.SendControl(new System.Text.Json.Nodes.JsonObject { ["op"] = "close", ["session"] = s.Session });
                await UntilSessionsAsync(0);
            }
            catch (Exception) { /* the test has said what went wrong; the host is ended below */ }
            await _second.DisposeAsync();
        }
        await PtyHostRouting.ResetForTestsAsync();
        _temp.Dispose();
    }

    [Fact]
    public void AConnectedHost_TakesBackWhatAnEarlierServerSaid()
    {
        var said = new List<string?>();
        PtyHostRouting.ReportTo(said.Add);
        Assert.Null(Assert.Single(said));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHostThatAnswersTooLate_StartedItOnce_AndWhatNobodyHoldsIsEnded(bool stdio)
    {
        var gate = HoldAnswers();
        try
        {
            _server.SpawnAnswerWithin = TimeSpan.FromMilliseconds(200);
            await Assert.ThrowsAsync<PtyHostSpawnUnsureException>(() => StartAsync(stdio, CancellationToken.None));
            await UntilSessionsAsync(1);
            await UntilStartedAsync();
        }
        finally { Release(gate); }

        await UntilSessionsAsync(0); // the late answer names a session nobody holds
        Assert.Single(await StartsAsync());
    }

    [Fact]
    public async Task ACallerThatCancels_LeavesNoProgramBehind()
    {
        var gate = HoldAnswers();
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
        var gate = HoldAnswers();
        try
        {
            var start = StartAsync(stdio: false, CancellationToken.None);
            await UntilStartedAsync();
            await _server.DisposeAsync();
            await Assert.ThrowsAsync<PtyHostSpawnUnsureException>(() => start.WaitAsync(TestTimeouts.Hang));
        }
        finally { Release(gate); }
        Assert.Single(await StartsAsync());
        Assert.Single(await _looker.ListAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AConnectionThatWasClosedAlready_WasNeverAsked()
    {
        await _server.DisposeAsync();
        await Assert.ThrowsAsync<PtyHostNotAskedException>(() => _server.SpawnAsync(Program(), CancellationToken.None));
        Assert.Empty(await _looker.ListAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ARequestTooLargeToSend_WasNeverAsked_AndTheConnectionStillWorks()
    {
        var program = Program();
        program.Environment = new Dictionary<string, string>(program.Environment) { ["TOO_LARGE"] = new string('x', PtyHostProtocol.MaxFrameBytes) };
        await Assert.ThrowsAsync<PtyHostNotAskedException>(() => _server.SpawnAsync(program, CancellationToken.None));
        Assert.Empty(await _server.ListAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ACallerThatCancelledBefore_StartsNothing()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _server.SpawnAsync(Program(), new CancellationToken(canceled: true)));
        Assert.Empty(await _server.ListAsync(CancellationToken.None));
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

    /// <summary>From here on the host's answers wait.</summary>
    private TaskCompletionSource HoldAnswers()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.ReadsHeldForTests = gate.Task;
        return gate;
    }

    private void Release(TaskCompletionSource gate)
    {
        _server.ReadsHeldForTests = null;
        gate.SetResult();
    }

    private Task UntilStartedAsync() => UntilAsync(async () => (await StartsAsync()).Length > 0, "the program to start");

    /// <summary>One line for each start. The program may be writing it, and Windows then refuses a reader that does not share.</summary>
    private async Task<string[]> StartsAsync()
    {
        try
        {
            await using var file = new FileStream(Starts, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file);
            return (await reader.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        catch (IOException) { return []; }
    }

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
