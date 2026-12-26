using System.Reflection;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Tests.Integration;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Regression tests for "failed command reported as success" (correctness review findings #3, #4):
///
///  1. Command completion must report the runspace's real exit code, not a hardcoded 0. A native
///     command that fails nonzero without throwing a .NET exception (e.g. <c>git push</c>) must
///     surface its actual code through SessionManagerInstance.LastExitCode and the sm.complete
///     notification, while a successful cmdlet still reports 0 (even after a prior native failure
///     left a stale $LASTEXITCODE).
///
///  2. ManagedProcess's PTY exit-code handoff between the exit event and the read loop must be
///     thread-safe: the read loop must observe the real exit code, never synthesize 0 over it.
///
/// SessionServer-namespace tests are excluded by the fast gate, so run these directly, e.g.:
///   dotnet test --filter FullyQualifiedName~CommandExitCodeTests
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class CommandExitCodeTests
{
    /// <summary>A native/external command that exits with the given code (sets $LASTEXITCODE).</summary>
    /// <remarks>
    /// <c>/bin/sh</c>, not <c>sh</c>: in a ps-bash runspace <c>sh</c> is an alias of its own Invoke-BashBash, so a bare
    /// <c>sh</c> runs no native program at all (see SessionEnvironmentContractTests).
    /// </remarks>
    private static string FailingNativeCommand(int code) =>
        OperatingSystem.IsWindows() ? $"cmd /c exit {code}" : $"/bin/sh -c \"exit {code}\"";

    // ---- Bug #1: real exit code, not hardcoded 0 ---------------------------

    [Fact]
    public async Task LastExitCode_FailedNativeCommand_ReportsRealCode()
    {
        using var sm = new SessionManagerInstance("exit-native-fail", "test");

        await sm.ExecuteAsync(FailingNativeCommand(7), _ => { }, _ => { }, _ => { });

        Assert.Equal(7, sm.LastExitCode);
    }

    [Fact]
    public async Task LastExitCode_SuccessfulCmdlet_ReportsZero_DespiteStaleLastExitCode()
    {
        using var sm = new SessionManagerInstance("exit-cmdlet-ok", "test");

        // Leave a stale nonzero $LASTEXITCODE behind from a failed native command...
        await sm.ExecuteAsync(FailingNativeCommand(7), _ => { }, _ => { }, _ => { });
        Assert.Equal(7, sm.LastExitCode);

        // ...a subsequent pure-cmdlet success must still report 0 (via $?, not stale $LASTEXITCODE).
        await sm.ExecuteAsync("Write-Output 'ok'", _ => { }, _ => { }, _ => { });
        Assert.Equal(0, sm.LastExitCode);
    }

    [Fact]
    public async Task LastExitCode_SuccessfulNativeCommand_ReportsZero()
    {
        using var sm = new SessionManagerInstance("exit-native-ok", "test");

        await sm.ExecuteAsync(FailingNativeCommand(0), _ => { }, _ => { }, _ => { });

        Assert.Equal(0, sm.LastExitCode);
    }

    /// <summary>In PowerShell's limited mode the capture works as well, and adds nothing to the command's own output.</summary>
    [Fact]
    public async Task LastExitCode_InLimitedMode_IsTheCommandsOwn_AndTheLimitIsSaidOnce()
    {
        BeagleTerm.PowerShell.PolicyRunspace.AskForTests.Value = () => System.Management.Automation.Security.SystemEnforcementMode.Enforce;
        try
        {
            using var sm = new SessionManagerInstance("exit-limited", "test");
            List<string> output = [], errors = [];
            async Task<int> RunAsync(string command, bool bash = false)
            {
                output.Clear();
                await sm.ExecuteAsync(command, o => output.Add(o.Content.TrimEnd()), _ => { }, errors.Add, bashMode: bash);
                return sm.LastExitCode;
            }

            Assert.Equal(0, await RunAsync("Write-Output \"$($ExecutionContext.SessionState.LanguageMode)\""));
            Assert.Equal(2, output.Count);
            Assert.StartsWith("PowerShell sessions follow", output[0]);
            Assert.Equal("ConstrainedLanguage", output[1]);
            Assert.Equal(0, await RunAsync("Write-Output 'ok'"));
            Assert.Equal(["ok"], output);
            Assert.Equal(7, await RunAsync(FailingNativeCommand(7)));
            Assert.Equal(7, await RunAsync(FailingNativeCommand(7), bash: true));
            Assert.Equal(0, await RunAsync(FailingNativeCommand(0), bash: true));
            Assert.Empty(errors);
            Assert.Equal(1, await RunAsync("Get-Item /no/such/thing"));
            Assert.Single(errors);
        }
        finally { BeagleTerm.PowerShell.PolicyRunspace.AskForTests.Value = null; }
    }

    /// <summary>
    /// A command that ends before the capture suffix runs — a top-level <c>exit N</c>,
    /// <c>return</c> or <c>break</c> — must not report the PREVIOUS command's code. The snapshot
    /// global was never reset, so <c>exit 3</c> after a success reported 0 (a failure shown as
    /// success), and anything after a failed native command reported its code. A hosted runspace
    /// has no host to receive <c>exit</c>'s code (no SetShouldExit, no $LASTEXITCODE), so "ended
    /// early" is reported as a generic failure.
    /// </summary>
    [Fact]
    public async Task LastExitCode_CommandEndingBeforeTheCapture_DoesNotReportThePreviousCommandsCode()
    {
        using var sm = new SessionManagerInstance("exit-early", "test");

        await sm.ExecuteAsync("Write-Output 'ok'", _ => { }, _ => { }, _ => { });
        Assert.Equal(0, sm.LastExitCode);
        await sm.ExecuteAsync("exit 3", _ => { }, _ => { }, _ => { });
        Assert.Equal(1, sm.LastExitCode);

        await sm.ExecuteAsync(FailingNativeCommand(7), _ => { }, _ => { }, _ => { });
        Assert.Equal(7, sm.LastExitCode);
        await sm.ExecuteAsync("return", _ => { }, _ => { }, _ => { });
        Assert.Equal(1, sm.LastExitCode);

        // And the next ordinary command is read afresh.
        await sm.ExecuteAsync("Write-Output 'again'", _ => { }, _ => { }, _ => { });
        Assert.Equal(0, sm.LastExitCode);
    }

    [Fact]
    public async Task SmComplete_FailedNativeCommand_CarriesRealExitCode()
    {
        var (server, bridge) = await InProcessSessionServer.CreateAsync();
        await using var _ = server;

        var completeTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? execId = null;

        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Method != "sm.complete" || e.Params is not { } p) return;
            if (execId != null && p.TryGetProperty("executionId", out var idEl)
                && idEl.GetString() != execId) return;
            if (p.TryGetProperty("exitCode", out var ecEl))
                completeTcs.TrySetResult(ecEl.GetInt32());
        }

        bridge.NotificationReceived += OnNotification;
        try
        {
            // bashMode:false so the native command is not routed through the bash transpiler.
            var resp = await bridge.SendRequestAsync("sm.exec",
                new { command = FailingNativeCommand(7), bashMode = false });
            Assert.False(resp.IsError, $"sm.exec failed: {resp.Error?.Message}");
            execId = resp.Result!.Value.GetProperty("executionId").GetString();

            var exitCode = await completeTcs.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(7, exitCode);
        }
        finally
        {
            bridge.NotificationReceived -= OnNotification;
        }
    }

    [Fact]
    public async Task PsComplete_FailedNativeCommand_CarriesRealExitCode()
    {
        // Terminal path server leg: ps.execute -> ps.complete must carry the real exit code
        // (ps.execute runs through the same SessionManagerInstance.ExecuteAsync as sm.exec).
        var (server, bridge) = await InProcessSessionServer.CreateAsync();
        await using var _ = server;

        var completeTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? execId = null;

        void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
        {
            if (e.Method != "ps.complete" || e.Params is not { } p) return;
            if (execId != null && p.TryGetProperty("executionId", out var idEl)
                && idEl.GetString() != execId) return;
            if (p.TryGetProperty("exitCode", out var ecEl))
                completeTcs.TrySetResult(ecEl.GetInt32());
        }

        bridge.NotificationReceived += OnNotification;
        try
        {
            var resp = await bridge.SendRequestAsync("ps.execute",
                new { command = FailingNativeCommand(7) });
            Assert.False(resp.IsError, $"ps.execute failed: {resp.Error?.Message}");
            execId = resp.Result!.Value.GetProperty("executionId").GetString();

            var exitCode = await completeTcs.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(7, exitCode);
        }
        finally
        {
            bridge.NotificationReceived -= OnNotification;
        }
    }

    // ---- Bug #2: thread-safe ManagedProcess exit-code handoff --------------

    /// <summary>How the exit reaches the process, relative to the end of its output.</summary>
    public enum ExitOrder
    {
        /// <summary>EOF first, then the exit (code + event): the read loop and the event race.</summary>
        EofThenExit,
        /// <summary>The exit event first, then EOF.</summary>
        ExitThenEof,
        /// <summary>
        /// The child has exited (its code is set and WaitForExit answers true) but the event has not
        /// reached this holder — it fired before the subscription. The read loop must take the code
        /// from the connection; the late event must not report a second time.
        /// </summary>
        ExitedButEventLate,
    }

    [Theory]
    [InlineData(ExitOrder.EofThenExit)]
    [InlineData(ExitOrder.ExitThenEof)]
    [InlineData(ExitOrder.ExitedButEventLate)]
    public async Task ManagedProcess_ReadLoop_HonorsRealExitCode_OverSynthesizedZero(ExitOrder order)
    {
        // The real exit code must win whichever of the read loop and ProcessExited learns it first;
        // what must never appear is an invented 0. Iterated because EofThenExit is a genuine race
        // between two threads — each iteration is still deterministic in what it must report.
        for (int iter = 0; iter < 25; iter++)
        {
            var pty = new ExitablePty();
            var model = new ProcessModel
            {
                Id = $"proc-{order}-{iter}",
                SessionManagerId = "sm",
                Kind = ProcessKind.Pty,
                Command = "x",
                Name = "x",
                StartedAt = DateTime.UtcNow
            };

            var reports = 0;
            var observed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var mp = new ManagedProcess(model, pty, (_, _, code) =>
            {
                Interlocked.Increment(ref reports);
                observed.TrySetResult(code);
            });

            var client = new ServerClient(
                new StreamReader(Stream.Null),
                new StreamWriter(Stream.Null) { AutoFlush = true });
            mp.AttachAndStartReading(client);

            switch (order)
            {
                case ExitOrder.EofThenExit:
                    pty.Reader.SignalEof();
                    pty.FireExited(42);
                    break;
                case ExitOrder.ExitThenEof:
                    pty.FireExited(42);
                    pty.Reader.SignalEof();
                    break;
                case ExitOrder.ExitedButEventLate:
                    pty.MarkExited(42);
                    pty.Reader.SignalEof();
                    break;
            }

            var code = await observed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (order == ExitOrder.ExitedButEventLate) pty.RaiseExited();

            Assert.Equal(42, code);
            Assert.Equal(42, model.ExitCode);
            Assert.Equal(1, Volatile.Read(ref reports));

            mp.Dispose();
        }
    }

    // ---- fakes -------------------------------------------------------------

    /// <summary>Blocks in ReadAsync until signaled, then returns 0 (EOF) so the read loop exits.</summary>
    private sealed class SignalableReader : Stream
    {
        private readonly TaskCompletionSource _eof = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void SignalEof() => _eof.TrySetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            using (ct.Register(() => _eof.TrySetResult()))
                await _eof.Task;
            return 0;
        }

        public override int Read(byte[] b, int o, int c) =>
            ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin w) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }

    private sealed class ExitablePty : IPtyConnection
    {
        public SignalableReader Reader { get; } = new();
        public Stream ReaderStream => Reader;
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4242;
        // Both real connections publish the code BEFORE they report the exit: Unix stores it, then
        // sets the event WaitForExit waits on, then raises ProcessExited; Windows reads
        // Process.ExitCode, which is valid once Process.WaitForExit answers true. The read loop
        // takes the code from here when WaitForExit(0) says the child has gone, so this fake must
        // keep that order too. It used to answer WaitForExit true from the start, so a read loop
        // that reached EOF before FireExited wrote the code read 0 — a race of the fake's own
        // making, which no real connection can produce.
        private readonly ManualResetEventSlim _exited = new(false);
        private int _exitCode;
        public int ExitCode => Volatile.Read(ref _exitCode);
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
        public bool WaitForExit(int ms) => _exited.Wait(ms);
        public void Kill() { }
        public void Resize(int cols, int rows) { }
        public void Dispose() => Reader.SignalEof();

        /// <summary>The child has exited: its code is set, then WaitForExit answers true.</summary>
        public void MarkExited(int code)
        {
            Volatile.Write(ref _exitCode, code);
            _exited.Set();
        }

        /// <summary>The exit event, carrying the code MarkExited set.</summary>
        public void RaiseExited() => ProcessExited?.Invoke(this, MakeExitArgs(ExitCode));

        public void FireExited(int code)
        {
            MarkExited(code);
            RaiseExited();
        }
    }

    /// <summary>Porta.Pty.PtyExitedEventArgs has only a non-public ctor; build one via reflection.</summary>
    private static PtyExitedEventArgs MakeExitArgs(int code) =>
        (PtyExitedEventArgs)Activator.CreateInstance(
            typeof(PtyExitedEventArgs),
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null, args: new object[] { code }, culture: null)!;
}
